using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KsefMonitor;

internal sealed class MyDrApiClient : IDisposable
{
    // Większa strona listy wizyt = mniej zapytań z miesięcznego limitu MyDR.
    // Dokumentacja nie podaje maksimum; jeśli serwer po cichu przytnie stronę,
    // count/next/last_page nadal prowadzą przez wszystkie strony, a odrzucenie
    // rozmiaru (400/404, niespójna paginacja) przełącza na dawne 100.
    public const int PreferredPageSize = 500;
    public const int LegacyPageSize = 100;
    public const int DefaultMaximumListingAttempts = 3;
    private const int MaximumPages = 400;
    private static readonly TimeSpan DefaultMinimumRequestInterval = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan OAuthExchangeTimeout = TimeSpan.FromSeconds(30);
    private static readonly Uri ProductionBaseUri = new("https://edm.mydr.pl/secure/ext_api/");
    private static readonly HashSet<string> SafeOAuthErrorCodes = new(StringComparer.Ordinal)
    {
        "access_denied",
        "invalid_client",
        "invalid_grant",
        "invalid_request",
        "invalid_scope",
        "server_error",
        "temporarily_unavailable",
        "unauthorized_client",
        "unsupported_grant_type"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false
    };

    private readonly HttpClient _http;
    private readonly Action<string>? _rotatedRefreshTokenHandler;
    // Wywoływane tuż przed wysłaniem KAŻDEGO żądania HTTP (OAuth, strony listy,
    // usługi, powtórzenia po 401). Licznik miesięcznego limitu może tu przerwać
    // operację wyjątkiem, zanim żądanie opuści komputer.
    private readonly Action? _beforeRequest;
    private readonly SemaphoreSlim _authGate = new(1, 1);
    private readonly SemaphoreSlim _requestPacingGate = new(1, 1);
    private readonly object _tokenStateLock = new();
    private readonly TimeSpan _minimumRequestInterval;
    private DateTimeOffset _nextApiRequestUtc;
    private string _clientId;
    private string _clientSecret;
    private string _refreshToken;
    private string? _accessToken;
    private DateTimeOffset _accessTokenValidUntilUtc;
    private string? _pendingRotatedRefreshToken;
    private int _oauthExchangeInFlight;
    private bool _disposed;
    private int _listingPageSize = PreferredPageSize;

    public MyDrApiClient(
        MyDrCredentials credentials,
        HttpMessageHandler? handler = null,
        Action<string>? rotatedRefreshTokenHandler = null,
        TimeSpan? minimumRequestInterval = null,
        MyDrAccessTokenLease? reusableAccessToken = null,
        Action? beforeRequest = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        credentials.NormalizeAfterLoad();

        _clientId = credentials.ClientId.Trim();
        _clientSecret = credentials.ClientSecret;
        _refreshToken = credentials.RefreshToken;
        _rotatedRefreshTokenHandler = rotatedRefreshTokenHandler;
        _beforeRequest = beforeRequest;
        // Ważny token z poprzedniej operacji: logowanie (wymiana Refresh Tokena)
        // nastąpi leniwie dopiero po jego wygaśnięciu albo odpowiedzi 401.
        if (reusableAccessToken is not null)
        {
            _accessToken = reusableAccessToken.AccessToken;
            _accessTokenValidUntilUtc = reusableAccessToken.ValidUntilUtc;
        }
        _minimumRequestInterval = minimumRequestInterval ?? DefaultMinimumRequestInterval;
        if (_minimumRequestInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(minimumRequestInterval));

        var effectiveHandler = handler ?? CreateDefaultHandler();
        _http = new HttpClient(effectiveHandler, disposeHandler: handler is null)
        {
            BaseAddress = ProductionBaseUri,
            Timeout = TimeSpan.FromSeconds(60)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductInformation.UserAgent);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<MyDrTokenResult> AuthenticateAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _authGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AuthenticateCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _authGate.Release();
        }
    }

    public string? TakeRotatedRefreshToken() => Interlocked.Exchange(ref _pendingRotatedRefreshToken, null);

    // Rozmiar strony listy wizyt. Po odrzuceniu dużej strony klient przechodzi
    // na LegacyPageSize; usługa zapamiętuje to dla kolejnych operacji.
    public int ListingPageSize
    {
        get => Volatile.Read(ref _listingPageSize);
        init => _listingPageSize = value is >= 1 and <= PreferredPageSize ? value : PreferredPageSize;
    }

    // Aktualny Access Token (tylko w pamięci), gdy nadal jest ważny.
    public MyDrAccessTokenLease? ExportAccessToken()
    {
        if (_disposed) return null;
        lock (_tokenStateLock)
            return string.IsNullOrWhiteSpace(_accessToken) || _accessTokenValidUntilUtc <= DateTimeOffset.UtcNow
                ? null
                : new MyDrAccessTokenLease(_accessToken, _accessTokenValidUntilUtc);
    }

    public async Task<IReadOnlyList<MyDrVisit>> GetPrivateVisitsAsync(
        DateOnly fromInclusive,
        DateOnly toInclusive,
        CancellationToken cancellationToken,
        int maximumListingAttempts = DefaultMaximumListingAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumListingAttempts, 1);
        for (var attempt = 1; ; attempt++)
        {
            var pageSize = ListingPageSize;
            try
            {
                return await GetPrivateVisitsOnceAsync(fromInclusive, toInclusive, pageSize, cancellationToken).ConfigureAwait(false);
            }
            catch (MyDrApiException exception) when (pageSize > LegacyPageSize && IsPageSizeRejection(exception))
            {
                // Jednorazowe przejście na sprawdzony rozmiar strony; nie zużywa
                // limitu prób, bo kolejna próba nie może już tu wrócić.
                Volatile.Write(ref _listingPageSize, LegacyPageSize);
                attempt--;
            }
            catch (MyDrApiException exception) when (exception.IsListingInconsistent && attempt < maximumListingAttempts)
            {
                await Task.Delay(ListingRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Tylko jednoznaczne sygnały odrzucenia rozmiaru strony: 400/404 na
    // pierwszej stronie, strona większa niż zamówiona albo numeracja stron
    // sprzeczna z count. Zmiana listy w trakcie stronicowania (404 na dalszej
    // stronie, brakujące wizyty) to IsListingInconsistent — ponawiamy wtedy
    // listę w tym samym rozmiarze, zamiast na stałe pięciokrotnie zwiększać
    // liczbę stron (i zapytań z miesięcznego limitu).
    // Błąd logowania (o/token/) przy leniwej wymianie tokena na 1. stronie to
    // nie odrzucenie rozmiaru strony: ponowienie wysłałoby ten sam Refresh Token.
    private static bool IsPageSizeRejection(MyDrApiException exception) =>
        !exception.IsOAuthFailure &&
        !exception.IsListingInconsistent &&
        (exception.IsPaginationMismatch ||
         exception.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);

    internal TimeSpan ListingRetryDelay { get; init; } = TimeSpan.FromSeconds(4);

    private async Task<IReadOnlyList<MyDrVisit>> GetPrivateVisitsOnceAsync(
        DateOnly fromInclusive,
        DateOnly toInclusive,
        int pageSize,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (toInclusive < fromInclusive)
            throw new ArgumentOutOfRangeException(nameof(toInclusive), "Data końcowa nie może być wcześniejsza od początkowej.");

        var visits = new Dictionary<long, MyDrVisit>();
        var completed = false;
        int? expectedCount = null;

        for (var pageNumber = 1; pageNumber <= MaximumPages; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativeUri = BuildVisitsUri(fromInclusive, toInclusive, pageNumber, pageSize);
            HttpResponseMessage sentResponse;
            try
            {
                sentResponse = await SendAuthorizedGetAsync(relativeUri, cancellationToken).ConfigureAwait(false);
            }
            catch (MyDrApiException exception) when (pageNumber > 1 && exception.StatusCode == HttpStatusCode.NotFound)
            {
                // Lista skróciła się w trakcie stronicowania (np. anulowana wizyta)
                // i kolejna strona przestała istnieć. To nie odrzucenie rozmiaru.
                throw new MyDrApiException("MyDR zmienił listę wizyt podczas pobierania stron.", HttpStatusCode.NotFound)
                {
                    IsTransient = true,
                    IsListingInconsistent = true
                };
            }
            using var response = sentResponse;
            var page = await DeserializeAsync<MyDrVisitPage>(
                response,
                "MyDR zwrócił niepoprawną listę wizyt.",
                cancellationToken).ConfigureAwait(false);

            if (page?.Results is null)
                throw new MyDrApiException("MyDR zwrócił niepełną listę wizyt.");
            // Serwer nie może zwrócić więcej, niż zamówiono; inaczej numeracja
            // stron nie odpowiada naszemu rozmiarowi i lista mogłaby mieć luki.
            if (page.Results.Count > pageSize)
                throw new MyDrApiException("MyDR zwrócił stronę wizyt większą niż zamówiona.") { IsPaginationMismatch = true };
            if (page.Count is { } count)
            {
                if (count < 0 || expectedCount is { } previousCount && previousCount != count)
                    throw new MyDrApiException("MyDR zmienił liczbę wizyt podczas pobierania stron.") { IsTransient = true, IsListingInconsistent = true };
                expectedCount = count;
            }

            foreach (var visit in page.Results)
            {
                if (visit is null || visit.Id <= 0)
                    throw new MyDrApiException("MyDR zwrócił wizytę bez poprawnego identyfikatora.");
                if (!string.IsNullOrWhiteSpace(visit.VisitKind) &&
                    !string.Equals(visit.VisitKind, "Prywatna", StringComparison.OrdinalIgnoreCase))
                    throw new MyDrApiException("MyDR zwrócił wizytę o innym rodzaju niż prywatna.");

                // Weryfikacja daty zapobiega zapisaniu częściowo uszkodzonej migawki.
                _ = visit.GetDate();
                if (!visits.TryAdd(visit.Id, visit))
                    throw new MyDrApiException("MyDR zwrócił tę samą wizytę na więcej niż jednej stronie.") { IsTransient = true, IsListingInconsistent = true };
            }

            if (IsLastPage(page, pageNumber))
            {
                completed = true;
                break;
            }

            // Strona niebędąca ostatnią pokazuje faktyczny rozmiar strony (także
            // po cichym przycięciu przez serwer). last_page musi się z nim zgadzać
            // — inaczej numeracja stron nie pasuje do zamówionego rozmiaru.
            if (page.Count is { } pageCount && page.LastPage is { } reportedLastPage)
            {
                if (page.Results.Count == 0)
                    throw new MyDrApiException("MyDR zwrócił pustą stronę wizyt przed ostatnią.") { IsPaginationMismatch = true };
                var effectiveLastPage = (pageCount + page.Results.Count - 1) / page.Results.Count;
                if (effectiveLastPage != reportedLastPage)
                    throw new MyDrApiException("MyDR zwrócił liczbę stron niezgodną z rozmiarem strony.") { IsPaginationMismatch = true };
            }
        }

        if (!completed) throw new MyDrApiException("MyDR zwrócił zbyt wiele stron z listą wizyt.");
        // Brakujące wizyty przy zgodnej numeracji stron to zwykle zmiana listy
        // w trakcie pobierania (np. wizyta przesunięta na wcześniejszy termin
        // przy sortowaniu po dacie) — ponawiamy listę w tym samym rozmiarze.
        if (expectedCount is { } total && visits.Count != total)
            throw new MyDrApiException("MyDR zwrócił niepełny zestaw wizyt dla wybranego miesiąca.") { IsTransient = true, IsListingInconsistent = true };

        return visits.Values
            .OrderBy(visit => visit.Date, StringComparer.Ordinal)
            .ThenBy(visit => visit.Id)
            .ToList();
    }

    public async Task<IReadOnlyList<MyDrAttachedPrivateService>> GetVisitServicesAsync(
        long visitId,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(visitId);

        using var response = await SendAuthorizedGetAsync(
            $"visits/{visitId.ToString(CultureInfo.InvariantCulture)}/services/",
            cancellationToken).ConfigureAwait(false);
        var services = await DeserializeServiceListAsync(response, cancellationToken).ConfigureAwait(false);

        if (services is null)
            throw new MyDrApiException("MyDR zwrócił niepełną listę usług wizyty.");
        if (services.Any(service => service is null || service.Id <= 0))
            throw new MyDrApiException("MyDR zwrócił usługę bez poprawnego identyfikatora.");
        if (services.Select(service => service.Id).Distinct().Count() != services.Count)
            throw new MyDrApiException("MyDR zwrócił tę samą usługę więcej niż jeden raz.");

        return services;
    }

    private static async Task<List<MyDrAttachedPrivateService>> DeserializeServiceListAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                var receivedKind = document.RootElement.ValueKind switch
                {
                    JsonValueKind.Object => "obiekt",
                    JsonValueKind.String => "tekst",
                    JsonValueKind.Number => "liczbę",
                    JsonValueKind.True or JsonValueKind.False => "wartość logiczną",
                    JsonValueKind.Null => "null",
                    _ => "inny format"
                };
                throw new MyDrApiException(
                    $"MyDR zwrócił niepoprawną listę usług wizyty: oczekiwano tablicy JSON, otrzymano {receivedKind}.");
            }

            return document.RootElement.Deserialize<List<MyDrAttachedPrivateService>>(JsonOptions)
                   ?? throw new MyDrApiException("MyDR zwrócił niepełną listę usług wizyty.");
        }
        catch (MyDrApiException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            // Nie logujemy odpowiedzi ani wyjątku parsera: elementy mogą zawierać
            // nazwy usług lub inne dane medyczne. DTO celowo odczytuje tylko id i value.
            throw new MyDrApiException(
                "MyDR zwrócił niepoprawną listę usług wizyty: typ jednego z wymaganych pól jest niezgodny z dokumentacją.");
        }
    }

    public static decimal GetServiceGrossValue(MyDrAttachedPrivateService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return service.GetGrossValue();
    }

    private async Task EnsureAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (HasUsableAccessToken()) return;

        await _authGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HasUsableAccessToken()) return;
            _ = await AuthenticateCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _authGate.Release();
        }
    }

    // Trwająca wymiana Refresh Tokena (od wysłania do zapisu nowego tokena).
    // Zamykanie aplikacji czeka wyłącznie na nią, a nie na całą synchronizację.
    public bool IsOAuthExchangeInFlight => Volatile.Read(ref _oauthExchangeInFlight) != 0;

    private async Task<MyDrTokenResult> AuthenticateCoreAsync(CancellationToken cancellationToken)
    {
        // Pełna bariera przed sprawdzeniem anulowania w ExchangeRefreshTokenAsync:
        // zamykanie najpierw anuluje, potem czyta flagę, więc żadna wymiana
        // nie może się rozpocząć niezauważona.
        Interlocked.Exchange(ref _oauthExchangeInFlight, 1);
        try
        {
            return await ExchangeRefreshTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _oauthExchangeInFlight, 0);
        }
    }

    private async Task<MyDrTokenResult> ExchangeRefreshTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_clientId) ||
            string.IsNullOrWhiteSpace(_clientSecret) ||
            string.IsNullOrWhiteSpace(_refreshToken))
            throw new MyDrApiException("Nie zapisano kompletnych danych dostępowych MyDR.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "o/token/")
        {
            Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("refresh_token", _refreshToken),
                new KeyValuePair<string, string>("client_id", _clientId),
                new KeyValuePair<string, string>("client_secret", _clientSecret)
            })
        };

        // Po wysłaniu żądania MyDR od razu unieważnia dotychczasowy Refresh
        // Token. Wymiany nie przerywamy więc zamykaniem aplikacji (np. przed
        // aktualizacją) — ogranicza ją tylko własny limit czasu — aby nowy token
        // zawsze dotarł do zapisu i nie trzeba było go wpisywać ponownie.
        cancellationToken.ThrowIfCancellationRequested();
        MyDrRawToken? token;
        using (var exchangeTimeout = new CancellationTokenSource(OAuthExchangeTimeout))
        {
            try
            {
                using var response = await SendAsync(request, isOAuthRequest: true, exchangeTimeout.Token).ConfigureAwait(false);
                token = await DeserializeAsync<MyDrRawToken>(
                    response,
                    "MyDR zwrócił niepoprawną odpowiedź podczas logowania.",
                    exchangeTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (exchangeTimeout.IsCancellationRequested)
            {
                throw new TimeoutException("MyDR nie odpowiedział na czas podczas logowania.");
            }
        }

        if (token is null)
            throw new MyDrApiException("MyDR zwrócił niepełne dane logowania.");

        // Nowy Refresh Token zapisujemy przed dalszą walidacją odpowiedzi:
        // nawet przy braku uprawnień poprzedni token jest już nieważny.
        string? rotatedRefreshToken = null;
        lock (_tokenStateLock)
        {
            if (!string.IsNullOrWhiteSpace(token.RefreshToken) &&
                !string.Equals(token.RefreshToken, _refreshToken, StringComparison.Ordinal))
            {
                _refreshToken = token.RefreshToken;
                rotatedRefreshToken = token.RefreshToken;
                _pendingRotatedRefreshToken = token.RefreshToken;
            }
        }

        // Zapis musi nastąpić bezpośrednio po każdej rotacji, również gdy nowe
        // logowanie zostało wywołane automatycznie po odpowiedzi HTTP 401.
        if (rotatedRefreshToken is not null) _rotatedRefreshTokenHandler?.Invoke(rotatedRefreshToken);

        if (string.IsNullOrWhiteSpace(token.AccessToken) ||
            token.ExpiresIn <= 0 ||
            !string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new MyDrApiException("MyDR zwrócił niepełne dane logowania.");

        var scopes = token.Scope?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (token.Requires2Fa || !scopes.Contains("external_api", StringComparer.Ordinal))
            throw new MyDrApiException("Dostęp MyDR wymaga potwierdzenia 2FA lub nie ma uprawnienia external_api.");

        lock (_tokenStateLock)
        {
            _accessToken = token.AccessToken;
            _accessTokenValidUntilUtc = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn);
        }

        return new MyDrTokenResult(rotatedRefreshToken);
    }

    private async Task<HttpResponseMessage> SendAuthorizedGetAsync(
        string relativeUri,
        CancellationToken cancellationToken)
    {
        await EnsureAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var attemptedToken = GetAccessToken();
        var response = await SendAuthorizedGetCoreAsync(relativeUri, attemptedToken, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            await EnsureSuccessAsync(response, isOAuthRequest: false, cancellationToken).ConfigureAwait(false);
            return response;
        }

        response.Dispose();
        InvalidateAccessToken(attemptedToken);
        await EnsureAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        response = await SendAuthorizedGetCoreAsync(relativeUri, GetAccessToken(), cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, isOAuthRequest: false, cancellationToken).ConfigureAwait(false);
        return response;
    }

    private async Task<HttpResponseMessage> SendAuthorizedGetCoreAsync(
        string relativeUri,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativeUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await SendAsync(request, isOAuthRequest: false, cancellationToken, ensureSuccess: false).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        bool isOAuthRequest,
        CancellationToken cancellationToken,
        bool ensureSuccess = true)
    {
        try
        {
            if (!isOAuthRequest) await WaitForApiRequestSlotAsync(cancellationToken).ConfigureAwait(false);
            _beforeRequest?.Invoke();
            var response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (ensureSuccess)
                await EnsureSuccessAsync(response, isOAuthRequest, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MyDrApiException)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new MyDrApiException("Nie udało się połączyć z MyDR. Sprawdź połączenie z internetem.") { IsTransient = true };
        }
    }

    private async Task WaitForApiRequestSlotAsync(CancellationToken cancellationToken)
    {
        if (_minimumRequestInterval <= TimeSpan.Zero) return;

        await _requestPacingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var delay = _nextApiRequestUtc - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            _nextApiRequestUtc = DateTimeOffset.UtcNow + _minimumRequestInterval;
        }
        finally
        {
            _requestPacingGate.Release();
        }
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        bool isOAuthRequest,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var statusCode = response.StatusCode;
        var retryAfter = GetRetryAfter(response.Headers.RetryAfter);
        string? oauthErrorCode = null;
        if (isOAuthRequest)
            oauthErrorCode = await ReadSafeOAuthErrorCodeAsync(response, cancellationToken).ConfigureAwait(false);

        response.Dispose();
        var message = isOAuthRequest
            ? CreateAuthenticationErrorMessage(statusCode, oauthErrorCode)
            : $"MyDR zwrócił błąd HTTP {(int)statusCode}.";
        throw new MyDrApiException(message, statusCode, oauthErrorCode, retryAfter)
        {
            IsTransient = statusCode is HttpStatusCode.RequestTimeout || (int)statusCode >= 500,
            IsOAuthFailure = isOAuthRequest
        };
    }

    private static async Task<string?> ReadSafeOAuthErrorCodeAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.String)
                return null;

            var code = error.GetString();
            return code is not null && SafeOAuthErrorCodes.Contains(code) ? code : null;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static string CreateAuthenticationErrorMessage(HttpStatusCode statusCode, string? oauthErrorCode) =>
        oauthErrorCode switch
        {
            "invalid_client" => "MyDR odrzucił Client ID lub Client Secret.",
            "invalid_grant" => "MyDR odrzucił Refresh Token. Zapisz aktualny token w ustawieniach.",
            "invalid_scope" => "Dane MyDR nie mają wymaganego uprawnienia external_api.",
            _ => $"MyDR odrzucił próbę logowania (HTTP {(int)statusCode})."
        };

    private static async Task<T?> DeserializeAsync<T>(
        HttpResponseMessage response,
        string safeErrorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            // Nie dołączamy wyjątku parsera: odpowiedź może zawierać dane medyczne
            // lub token, które nie powinny trafić do logu aplikacji.
            throw new MyDrApiException(safeErrorMessage);
        }
    }

    private static string BuildVisitsUri(DateOnly fromInclusive, DateOnly toInclusive, int pageNumber, int pageSize) =>
        "visits/?visit_kind=Prywatna" +
        $"&date_from={fromInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" +
        $"&date_to={toInclusive.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" +
        $"&ordering=date&page={pageNumber.ToString(CultureInfo.InvariantCulture)}" +
        $"&page_size={pageSize.ToString(CultureInfo.InvariantCulture)}";

    private static bool IsLastPage(MyDrVisitPage page, int requestedPage)
    {
        if (page.CurrentPage is { } currentPage && currentPage != requestedPage)
            throw new MyDrApiException("MyDR zwrócił nieprawidłowy numer strony wizyt.") { IsPaginationMismatch = true };

        if (page.LastPage is { } lastPage)
        {
            if (lastPage < 1 || lastPage < requestedPage)
                throw new MyDrApiException("MyDR zwrócił nieprawidłową liczbę stron wizyt.") { IsPaginationMismatch = true };
            return requestedPage >= lastPage;
        }

        // Pole next służy wyłącznie jako informacja, że istnieje kolejna strona.
        // Adresu z odpowiedzi celowo nie używamy, więc host pozostaje produkcyjny.
        return string.IsNullOrWhiteSpace(page.Next);
    }

    private bool HasUsableAccessToken()
    {
        lock (_tokenStateLock)
            return !string.IsNullOrWhiteSpace(_accessToken) &&
                   _accessTokenValidUntilUtc > DateTimeOffset.UtcNow.AddMinutes(1);
    }

    private string GetAccessToken()
    {
        lock (_tokenStateLock)
            return _accessToken ?? throw new MyDrApiException("Nie udało się uzyskać dostępu do MyDR.");
    }

    private void InvalidateAccessToken(string attemptedToken)
    {
        lock (_tokenStateLock)
        {
            if (!string.Equals(_accessToken, attemptedToken, StringComparison.Ordinal)) return;
            _accessToken = null;
            _accessTokenValidUntilUtc = default;
        }
    }

    private static TimeSpan? GetRetryAfter(RetryConditionHeaderValue? value)
    {
        if (value?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (value?.Date is not { } date) return null;
        var delay = date - DateTimeOffset.UtcNow;
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    private static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        // OAuth wysyła Client Secret i Refresh Token w treści POST. Nie wolno
        // automatycznie powtarzać tego żądania pod adresem z nagłówka Location.
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_tokenStateLock)
        {
            _clientId = string.Empty;
            _clientSecret = string.Empty;
            _refreshToken = string.Empty;
            _accessToken = null;
            _pendingRotatedRefreshToken = null;
            _accessTokenValidUntilUtc = default;
        }
        _authGate.Dispose();
        _requestPacingGate.Dispose();
        _http.Dispose();
    }
}

internal sealed class MyDrApiException : Exception
{
    public MyDrApiException(string message)
        : base(message)
    {
    }

    public MyDrApiException(
        string message,
        HttpStatusCode? statusCode,
        string? oauthErrorCode = null,
        TimeSpan? retryAfter = null)
        : base(message)
    {
        StatusCode = statusCode;
        OAuthErrorCode = oauthErrorCode;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode? StatusCode { get; }
    public string? OAuthErrorCode { get; }
    public TimeSpan? RetryAfter { get; }

    // Błąd sieci, przekroczenie czasu albo 5xx — warto spróbować tego samego dnia.
    public bool IsTransient { get; init; }

    // Lista wizyt zmieniła się w trakcie stronicowania (rejestracja dodała lub
    // anulowała wizytę). Ponowienie listy od pierwszej strony zwykle wystarcza.
    public bool IsListingInconsistent { get; init; }

    // Numeracja stron lub liczba wyników nie zgadza się z zamówionym rozmiarem
    // strony (np. serwer przyciął page_size inaczej, niż opisał to w last_page).
    public bool IsPaginationMismatch { get; init; }

    // Odpowiedź błędu z wymiany tokena (o/token/), a nie z API wizyt.
    public bool IsOAuthFailure { get; init; }
}
