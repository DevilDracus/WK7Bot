namespace WK7Bot.Services;

using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WK7Bot.Core.Utilities;
using WK7Bot.Models;
using WK7Bot.Options;
using WK7Bot.Services.Interfaces;

/// <summary>
/// Communicates with Google Gemini REST API endpoints using structured JSON schemas to retrieve seasonal produce and dialysis-safe recipes.
/// </summary>
public class GeminiFoodService : IGeminiFoodService
{
    private readonly HttpClient _httpClient;
    private readonly Wk7BotOptions _options;
    private readonly ILogger<GeminiFoodService> _logger;
    private readonly ICircuitBreaker _circuitBreaker;

    /// <summary>
    /// Models resolved from the API (or from configuration) on first use, so discovery costs one
    /// request per process rather than one per generation.
    /// </summary>
    private IReadOnlyList<string>? _candidateModels;

    /// <summary>
    /// Primary Gemini model used for structured output generation.
    /// </summary>
    private const string PrimaryModel = "gemini-3.8-flash";

    /// <summary>Base retry delay in milliseconds for transient Gemini failures.</summary>
    private const int GeminiRetryDelayMilliseconds = 2000;

    /// <summary>Top-K sampling parameter sent to the Gemini API.</summary>
    private const int GeminiTopK = 40;

    /// <summary>Maximum output token budget requested from the Gemini API.</summary>
    private const int GeminiMaxOutputTokens = 8192;

    /// <summary>
    /// Lite fallback model tried when the primary model is unavailable.
    /// </summary>
    private const string FallbackModel = "gemini-3.1-flash-lite";

    /// <summary>
    /// Delay before the first retry of a transient (429/503) Gemini failure; doubles per attempt.
    /// Virtual so tests can override it to zero instead of sleeping through real backoff.
    /// </summary>
    protected virtual TimeSpan RetryDelay => TimeSpan.FromMilliseconds(GeminiRetryDelayMilliseconds);

    /// <summary>
    /// Additional delay applied when the server returns 503 Service Unavailable,
    /// on top of the regular exponential backoff.
    /// </summary>
    protected virtual TimeSpan ServiceUnavailableExtraDelay => TimeSpan.FromSeconds(3);

    /// <summary>
    /// Deserializer options for the structured answer: property names arrive from the model, so
    /// matching is case-insensitive to tolerate casing drift without silently dropping all values.
    /// </summary>
    private static readonly JsonSerializerOptions StructuredAnswerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Determines whether an exception represents a transient failure that may succeed on retry.
    /// </summary>
    /// <param name="ex">The exception to inspect.</param>
    /// <returns><see langword="true"/> when the failure is likely transient.</returns>
    private static bool IsTransient(Exception ex)
    {
        return ex is HttpRequestException
            or TimeoutException
            or TaskCanceledException
            or IOException
            or JsonException;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GeminiFoodService"/> class.
    /// </summary>
    /// <param name="httpClient">The HTTP client instance.</param>
    /// <param name="options">The strongly-typed options instance containing configuration parameters.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="circuitBreaker">The circuit breaker for Gemini API calls.</param>
    /// <exception cref="ArgumentNullException">Thrown when required dependencies are null.</exception>
    public GeminiFoodService(
        HttpClient httpClient,
        IOptions<Wk7BotOptions> options,
        ILogger<GeminiFoodService> logger,
        ICircuitBreaker circuitBreaker)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        // Typed HTTP client timeout is configured centrally in ServiceCollectionExtensions.
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _circuitBreaker = circuitBreaker ?? throw new ArgumentNullException(nameof(circuitBreaker));
    }

    /// <summary>
    /// Queries the Gemini API for seasonal fruits, vegetables, herbs, and nuts for a given month and region.
    /// </summary>
    /// <param name="dateTime">The target month date instance.</param>
    /// <param name="cancellationToken">A token to monitor for task cancellation.</param>
    /// <returns>A structured <see cref="SeasonalFoodData"/> instance or null if processing fails.</returns>
    public async Task<SeasonalFoodData?> GetSeasonalProduceAsync(DateTime dateTime, CancellationToken cancellationToken = default)
    {
        if (_circuitBreaker.IsCircuitOpen())
        {
            _logger.LogWarning("Gemini circuit breaker is open; skipping seasonal produce request.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(_options.GeminiApiKey))
        {
            _logger.LogWarning("Gemini API key is missing. Skipping seasonal produce generation.");
            return null;
        }

        string monthName = dateTime.GermanMonthName();
        var (prompt, jsonSchema) = GeminiPromptBuilder.BuildSeasonalProduce(monthName);

        var result = await RequestGeminiStructuredOutputAsync<SeasonalFoodData>(prompt, jsonSchema, cancellationToken);

        if (result != null)
        {
            _circuitBreaker.RecordSuccess();
        }
        else
        {
            _circuitBreaker.RecordFailure();
        }

        return result;
    }

    /// <summary>
    /// Queries the Gemini API to generate a dialysis and immunosuppressive recipient-friendly recipe using current seasonal produce.
    /// </summary>
    /// <param name="dateTime">The target date used to determine seasonal ingredients.</param>
    /// <param name="cancellationToken">A token to monitor for task cancellation.</param>
    /// <returns>A structured <see cref="RenalRecipeData"/> instance containing diet tags and instructions, or null if processing fails.</returns>
    public async Task<RenalRecipeData?> GetWeeklyRenalRecipeAsync(DateTime dateTime, CancellationToken cancellationToken = default)
    {
        if (_circuitBreaker.IsCircuitOpen())
        {
            _logger.LogWarning("Gemini circuit breaker is open; skipping renal recipe request.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(_options.GeminiApiKey))
        {
            _logger.LogWarning("Gemini API key is missing. Skipping renal recipe generation.");
            return null;
        }

        string monthName = dateTime.GermanMonthName();
        var (prompt, jsonSchema) = GeminiPromptBuilder.BuildWeeklyRenalRecipe(monthName);

        var result = await RequestGeminiStructuredOutputAsync<RenalRecipeData>(prompt, jsonSchema, cancellationToken);

        if (result != null)
        {
            _circuitBreaker.RecordSuccess();
        }
        else
        {
            _circuitBreaker.RecordFailure();
        }

        return result;
    }

    /// <summary>
    /// Re-shapes a scraped recipe into the canonical recipe format via Gemini structured output, preserving the
    /// original source link and never adding diet tags or medical notes.
    /// </summary>
    /// <param name="recipe">The parsed recipe to normalise.</param>
    /// <param name="cancellationToken">A token to monitor for task cancellation.</param>
    /// <returns>The formatted recipe, or <see langword="null"/> when the API key is missing, the call fails, or the
    /// structured answer is unusable.</returns>
    public async Task<RenalRecipeData?> FormatRecipeAsync(RenalRecipeData recipe, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipe);

        if (string.IsNullOrWhiteSpace(_options.GeminiApiKey))
        {
            _logger.LogWarning("Gemini API key is missing. Skipping recipe formatting.");
            return null;
        }

        var scrapedRecipe = new JsonObject
        {
            ["title"] = recipe.Title,
            ["description"] = recipe.Description,
            ["prep_time"] = recipe.PrepTime,
            ["cook_time"] = recipe.CookTime,
            ["servings"] = recipe.Servings,
            ["ingredients"] = new JsonArray(recipe.Ingredients.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()),
            ["instructions"] = new JsonArray(recipe.Instructions.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray())
        };

        var (prompt, jsonSchema) = GeminiPromptBuilder.BuildFormatRecipe(scrapedRecipe);

        var formatted = await RequestGeminiStructuredOutputAsync<RenalRecipeData>(prompt, jsonSchema, cancellationToken);

        if (formatted == null)
        {
            _circuitBreaker.RecordFailure();
            return null;
        }

        if (string.IsNullOrWhiteSpace(formatted.Title)
            || formatted.Ingredients is not { Count: > 0 }
            || formatted.Instructions is not { Count: > 0 })
        {
            _circuitBreaker.RecordFailure();
            _logger.LogWarning("Gemini returned an unusable formatted recipe (title/ingredients/steps missing).");
            return null;
        }

        // Formatting must never lose content: if Gemini dropped steps or ingredients, keep the raw scrape instead.
        if (recipe.Instructions.Count > 0 && formatted.Instructions.Count < recipe.Instructions.Count)
        {
            _logger.LogWarning(
                "Gemini kept only {Formatted} of {Original} steps while formatting; posting the raw recipe instead.",
                formatted.Instructions.Count,
                recipe.Instructions.Count);
            return null;
        }

        if (recipe.Ingredients.Count > 0 && formatted.Ingredients.Count < recipe.Ingredients.Count)
        {
            _logger.LogWarning(
                "Gemini kept only {Formatted} of {Original} ingredients while formatting; posting the raw recipe instead.",
                formatted.Ingredients.Count,
                recipe.Ingredients.Count);
            return null;
        }

        // Formatting must never carry provenance away or introduce unverified medical claims.
        formatted = formatted with
        {
            SourceUrl = recipe.SourceUrl,
            ImageUrl = recipe.ImageUrl,
            SeasonalIngredientsUsed = [],
            DietTags = [],
            TransplantSafetyNotes = string.Empty
        };

        return formatted;
    }

    /// <summary>
    /// Ranks a model name so the most dependable option is tried first: a <c>-latest</c> alias is
    /// preferred over a dated build, a general flash model over a lite one, and anything preview,
    /// experimental or multimodal-omni last — those are the names that answered 429 in practice.
    /// </summary>
    /// <param name="modelName">The model name reported by the API.</param>
    /// <returns>A sort key; lower is more preferred.</returns>
    private static int ModelRank(string modelName)
    {
        int rank = 0;

        if (modelName.Contains("latest", StringComparison.OrdinalIgnoreCase))
        {
            rank -= 40;
        }

        if (modelName.Contains("preview", StringComparison.OrdinalIgnoreCase))
        {
            rank += 60;
        }

        if (modelName.Contains("experimental", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("exp-", StringComparison.OrdinalIgnoreCase))
        {
            rank += 60;
        }

        if (modelName.Contains("thinking", StringComparison.OrdinalIgnoreCase))
        {
            rank += 40;
        }

        if (modelName.Contains("omni", StringComparison.OrdinalIgnoreCase))
        {
            rank += 30;
        }

        if (modelName.Contains("flash", StringComparison.OrdinalIgnoreCase))
        {
            rank -= 10;
        }

        if (modelName.Contains("lite", StringComparison.OrdinalIgnoreCase))
        {
            rank += 15;
        }

        if (modelName.Contains("pro", StringComparison.OrdinalIgnoreCase))
        {
            rank += 5;
        }

        return rank;
    }

    /// <summary>
    /// Filters out models that cannot answer a text generation request, however many methods the
    /// API advertises for them.
    /// </summary>
    /// <param name="modelName">The model name reported by the API.</param>
    /// <returns><see langword="true"/> when the model is not a text generator.</returns>
    private static bool IsNonTextModel(string modelName)
    {
        return modelName.Contains("embedding", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("image", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("imagen", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("tts", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("audio", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("veo", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns the Gemini models to try, in order of preference. An explicit <c>gemini_models</c>
    /// configuration wins; otherwise the API is asked which models the key can use, which keeps
    /// generation working when a model is renamed or retired.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation.</param>
    /// <returns>An ordered, non-empty list of model names.</returns>
    private async Task<IReadOnlyList<string>> GetCandidateModelsAsync(CancellationToken cancellationToken)
    {
        if (_options.GeminiModels is { Length: > 0 })
        {
            return _options.GeminiModels;
        }

        if (_candidateModels is { Count: > 0 })
        {
            return _candidateModels;
        }

        List<string> discovered = [];
        try
        {
            string url = $"https://generativelanguage.googleapis.com/v1beta/models?key={_options.GeminiApiKey}";
            using HttpResponseMessage response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("models", out JsonElement models))
                {
                    foreach (JsonElement model in models.EnumerateArray())
                    {
                        string? name = model.TryGetProperty("name", out JsonElement nameElement)
                            ? nameElement.GetString()
                            : null;
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            continue;
                        }

                        if (!model.TryGetProperty("supportedGenerationMethods", out JsonElement methods))
                        {
                            continue;
                        }

                        bool canGenerate = false;
                        foreach (JsonElement method in methods.EnumerateArray())
                        {
                            if (string.Equals(method.GetString(), "generateContent", StringComparison.Ordinal))
                            {
                                canGenerate = true;
                                break;
                            }
                        }

                        if (canGenerate)
                        {
                            discovered.Add(name.Replace("models/", string.Empty, StringComparison.Ordinal));
                        }
                    }
                }
            }
            else
            {
                _logger.LogWarning("Gemini model listing returned {Status}; falling back to configured defaults.", response.StatusCode);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or IOException)
        {
            _logger.LogWarning(ex, "Could not list Gemini models; falling back to the built-in candidates.");
        }

        List<string> ordered = discovered
            .Where(m => !IsNonTextModel(m))
            .OrderBy(ModelRank)
            .ThenByDescending(m => m, StringComparer.Ordinal)
            .Take(6)
            .ToList();

        if (ordered.Count == 0)
        {
            ordered = discovered
                .Where(m => !IsNonTextModel(m))
                .Take(6)
                .ToList();
        }

        if (ordered.Count == 0)
        {
            ordered = [PrimaryModel, FallbackModel];
        }

        _candidateModels = ordered;
        _logger.LogInformation("Gemini models in use: {Models}", string.Join(", ", ordered));
        return ordered;
    }

    /// <summary>
    /// Submits a structured JSON generation payload to Gemini with automatic model fallback and retries on 503/429 errors.
    /// </summary>
    private async Task<TResponse?> RequestGeminiStructuredOutputAsync<TResponse>(string prompt, JsonObject jsonSchema, CancellationToken cancellationToken = default) where TResponse : class
    {
        if (_circuitBreaker.IsCircuitOpen())
        {
            return null;
        }
        // Ask which models this key can actually use; a retired name would otherwise fail every
        // call and trip the circuit breaker with a misleading error.
        IReadOnlyList<string> candidateModels = await GetCandidateModelsAsync(cancellationToken).ConfigureAwait(false);

        foreach (var modelName in candidateModels)
        {
            var result = await TryExecuteRequestWithRetryAsync<TResponse>(modelName, prompt, jsonSchema, cancellationToken);
            if (result != null)
            {
                _circuitBreaker.RecordSuccess();
                return result;
            }

            _logger.LogWarning("Model {ModelName} failed or was unavailable. Trying next candidate...", modelName);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        _circuitBreaker.RecordFailure();
        _logger.LogError("All candidate Gemini models failed to yield a response.");
        return null;
    }

    /// <summary>
    /// Executes the HTTP REST API call to Gemini with exponential backoff for transient 503 / 429 status codes.
    /// </summary>
    private async Task<TResponse?> TryExecuteRequestWithRetryAsync<TResponse>(string modelName, string prompt, JsonObject jsonSchema, CancellationToken cancellationToken) where TResponse : class
    {
        int maxRetries = 3;
        int delayMs = (int)RetryDelay.TotalMilliseconds;

        string requestUrl = $"https://generativelanguage.googleapis.com/v1beta/models/{modelName}:generateContent?key={_options.GeminiApiKey}";

        var requestPayload = BuildGeminiRequestPayload(prompt, jsonSchema);

        // Propagate cancellation immediately if the token is already cancelled.
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var response = await HttpRetry.ExecuteAsync(
                async () =>
                {
                    string jsonPayload = JsonSerializer.Serialize(requestPayload, Wk7BotJsonContext.Default.JsonObject);
                    using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                    return await _httpClient.PostAsync(requestUrl, content, cancellationToken).ConfigureAwait(false);
                },
                maxRetries,
                // A 429 means this model's quota is spent, not that the attempt was unlucky.
                // Retrying it burns the remaining budget and delays the next candidate, so only
                // server-side faults are retried in place.
                static r => (int)r.StatusCode >= 500,
                attempt => TimeSpan.FromMilliseconds(delayMs * (1 << (attempt - 1))),
                r => r.StatusCode == HttpStatusCode.ServiceUnavailable ? ServiceUnavailableExtraDelay : TimeSpan.Zero,
                ex => IsTransient(ex),
                cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                string responseJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var parsed = ParseGeminiResponse<TResponse>(responseJson);
                if (parsed is not null)
                {
                    return parsed;
                }
                return null;
            }

            int statusCode = (int)response.StatusCode;
            string errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogWarning(
                "Gemini API call to model {Model} failed with status code {StatusCode}: {ErrorBody}",
                modelName,
                response.StatusCode,
                errorBody.Length > 300 ? string.Concat(errorBody.AsSpan(0, 300), " …") : errorBody);

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Gemini request for model {Model} timed out: {Message}", modelName, ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gemini request for model {Model} failed: {Message}", modelName, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Builds the request payload for the Gemini structured output API.
    /// </summary>
    private static JsonObject BuildGeminiRequestPayload(string prompt, JsonObject jsonSchema)
    {
        // Deep clone jsonSchema to avoid "node already has a parent" when reused across calls
        var schemaClone = JsonSerializer.Deserialize<JsonObject>(JsonSerializer.Serialize(jsonSchema, Wk7BotJsonContext.Default.JsonObject), Wk7BotJsonContext.Default.JsonObject)!;

        var payload = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = prompt }
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["responseMimeType"] = "application/json",
                ["responseJsonSchema"] = schemaClone,
                ["temperature"] = 0.1,
                ["topP"] = 0.8,
                ["topK"] = GeminiTopK,
                ["maxOutputTokens"] = GeminiMaxOutputTokens
            }
        };
        return payload;
    }

    /// <summary>
    /// Parses the Gemini API response into the target response type.
    /// </summary>
    private static TResponse? ParseGeminiResponse<TResponse>(string responseJson) where TResponse : class
    {
        try
        {
            using var document = JsonDocument.Parse(responseJson);
            var root = document.RootElement;

            // Gemini structured output returns candidates[0].content.parts[0].text as JSON string
            if (root.TryGetProperty("candidates", out var candidates) &&
                candidates.ValueKind == JsonValueKind.Array &&
                candidates.GetArrayLength() > 0)
            {
                var candidate = candidates[0];
                if (candidate.TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array &&
                    parts.GetArrayLength() > 0)
                {
                    var part = parts[0];
                    if (part.TryGetProperty("text", out var textElement) &&
                        textElement.ValueKind == JsonValueKind.String)
                    {
                        var jsonText = textElement.GetString();
                        if (!string.IsNullOrWhiteSpace(jsonText))
                        {
                            return JsonSerializer.Deserialize<TResponse>(jsonText, StructuredAnswerOptions);
                        }
                    }
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
