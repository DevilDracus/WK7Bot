namespace WK7Bot.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

/// <summary>
/// Durable per-channel cursor plus a de-duplication ledger for the Alexa mention watcher.
/// </summary>
/// <remarks>
/// The watcher polls every channel, so it needs to know how far it has already read in each one;
/// and because the gateway event path can deliver the same message first, it also needs to
/// remember which messages were already announced so a mention is never pushed to Alexa twice.
/// The file is written atomically so a crash mid-write cannot leave unreadable state behind.
/// </remarks>
public sealed class MentionWatchState
{
    /// <summary>How many recently announced message IDs are remembered for de-duplication.</summary>
    private const int MaxNotifiedIds = 500;

    private readonly object _gate = new();
    private readonly Dictionary<ulong, ulong> _cursors = new();
    private readonly HashSet<ulong> _notified = new();
    private readonly Queue<ulong> _notifiedOrder = new();
    private readonly string _path;

    /// <summary>
    /// Initializes a new instance of the <see cref="MentionWatchState"/> class.
    /// </summary>
    /// <param name="path">Absolute path of the JSON state file.</param>
    public MentionWatchState(string path)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? throw new ArgumentException("State path must be provided.", nameof(path))
            : path;
    }

    /// <summary>
    /// Gets the default state path: the add-on data directory when it exists, otherwise the
    /// application directory, so local runs do not fail for want of /data.
    /// </summary>
    public static string DefaultPath
    {
        get
        {
            if (Directory.Exists("/data"))
            {
                return "/data/mention-watch-state.json";
            }

            return Path.Combine(AppContext.BaseDirectory, "mention-watch-state.json");
        }
    }

    /// <summary>
    /// Gets the number of channels with a stored cursor.
    /// </summary>
    public int CursorCount
    {
        get
        {
            lock (_gate)
            {
                return _cursors.Count;
            }
        }
    }

    /// <summary>
    /// Reads the state file, ignoring a missing or corrupt document so the watcher starts clean
    /// rather than refusing to run.
    /// </summary>
    public void Load()
    {
        lock (_gate)
        {
            _cursors.Clear();
            _notified.Clear();
            _notifiedOrder.Clear();

            if (!File.Exists(_path))
            {
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_path, Encoding.UTF8));
                JsonElement root = document.RootElement;

                if (root.TryGetProperty("cursors", out JsonElement cursors)
                    && cursors.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty entry in cursors.EnumerateObject())
                    {
                        if (ulong.TryParse(entry.Name, out ulong channelId)
                            && ulong.TryParse(entry.Value.GetString(), out ulong messageId))
                        {
                            _cursors[channelId] = messageId;
                        }
                    }
                }

                if (root.TryGetProperty("notified", out JsonElement notified)
                    && notified.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in notified.EnumerateArray())
                    {
                        if (ulong.TryParse(item.GetString(), out ulong messageId) && _notified.Add(messageId))
                        {
                            _notifiedOrder.Enqueue(messageId);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _cursors.Clear();
                _notified.Clear();
                _notifiedOrder.Clear();
            }
        }
    }

    /// <summary>
    /// Writes the current state to disk.
    /// </summary>
    public void Save()
    {
        lock (_gate)
        {
            try
            {
                string? directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                using var buffer = new MemoryStream();
                using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();

                    writer.WriteStartObject("cursors");
                    foreach (KeyValuePair<ulong, ulong> cursor in _cursors)
                    {
                        writer.WriteString(cursor.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), cursor.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    writer.WriteEndObject();

                    writer.WriteStartArray("notified");
                    foreach (ulong messageId in _notifiedOrder)
                    {
                        writer.WriteStringValue(messageId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    writer.WriteEndArray();

                    writer.WriteEndObject();
                }

                string temporary = _path + ".tmp";
                File.WriteAllBytes(temporary, buffer.ToArray());
                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Losing the cursor costs at most one repeated or one missed announcement; crashing
                // the service over a full disk would cost every future one.
            }
        }
    }

    /// <summary>
    /// Gets the highest message ID already processed in a channel.
    /// </summary>
    /// <param name="channelId">The channel identifier.</param>
    /// <param name="messageId">The stored cursor when found.</param>
    /// <returns><see langword="true"/> when a cursor exists for the channel.</returns>
    public bool TryGetCursor(ulong channelId, out ulong messageId)
    {
        lock (_gate)
        {
            return _cursors.TryGetValue(channelId, out messageId);
        }
    }

    /// <summary>
    /// Records the highest message ID processed in a channel.
    /// </summary>
    /// <param name="channelId">The channel identifier.</param>
    /// <param name="messageId">The message identifier to store.</param>
    public void SetCursor(ulong channelId, ulong messageId)
    {
        lock (_gate)
        {
            if (!_cursors.TryGetValue(channelId, out ulong existing) || messageId > existing)
            {
                _cursors[channelId] = messageId;
            }
        }
    }

    /// <summary>
    /// Claims a message for notification, returning <see langword="false"/> when it was already
    /// announced through the other code path.
    /// </summary>
    /// <param name="messageId">The message identifier to claim.</param>
    /// <returns><see langword="true"/> when this call owns the notification.</returns>
    public bool TryClaim(ulong messageId)
    {
        lock (_gate)
        {
            if (!_notified.Add(messageId))
            {
                return false;
            }

            _notifiedOrder.Enqueue(messageId);
            while (_notifiedOrder.Count > MaxNotifiedIds)
            {
                _notified.Remove(_notifiedOrder.Dequeue());
            }

            return true;
        }
    }
}
