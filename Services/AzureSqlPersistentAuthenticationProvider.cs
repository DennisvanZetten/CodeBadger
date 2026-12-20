using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Identity.Client;
using Microsoft.Extensions.Logging;

namespace CodeBadger.Services;

// Own the MSAL cache: SqlClient's default provider only caches in memory.
internal sealed class AzureSqlPersistentAuthenticationProvider : SqlAuthenticationProvider
{
    // The public client used by Microsoft.Data.SqlClient (no client secret).
    private const string ClientId = "2fd908ad-0664-4344-b9be-cd3e8b574c38";
    private readonly ConcurrentDictionary<string, IPublicClientApplication> _applications = new();
    private readonly Guid _profileId;
    private readonly string _identity;
    private readonly ILogger _logger;

    public AzureSqlPersistentAuthenticationProvider(Guid profileId, string endpoint, string userName, ILogger logger)
    {
        _profileId = profileId;
        _logger = logger;
        _identity = endpoint.Trim().ToUpperInvariant() + "\n" + userName.Trim().ToUpperInvariant();
    }

    public override bool IsSupported(SqlAuthenticationMethod method) => method == SqlAuthenticationMethod.ActiveDirectoryInteractive;

    public override async Task<SqlAuthenticationToken> AcquireTokenAsync(SqlAuthenticationParameters parameters)
    {
        var app = _applications.GetOrAdd(parameters.Authority, CreateApplication);
        var scopes = new[] { parameters.Resource.EndsWith("/.default", StringComparison.Ordinal)
            ? parameters.Resource : parameters.Resource.TrimEnd('/') + "/.default" };
        var accounts = (await app.GetAccountsAsync().ConfigureAwait(false)).ToList();
        _logger.LogInformation("Azure SQL sign-in cache for profile {ProfileId} contains {AccountCount} accounts.", _profileId, accounts.Count);
        var account = string.IsNullOrWhiteSpace(parameters.UserId)
            ? accounts.Count == 1 ? accounts[0] : null
            : accounts.FirstOrDefault(item => item.Username.Equals(parameters.UserId.Trim(), StringComparison.OrdinalIgnoreCase));
        // Login hints can be aliases or guest identities rather than MSAL's
        // canonical username. This cache is isolated by profile, endpoint, hint
        // and authority: its single account is the identity previously chosen
        // interactively for precisely this profile, not an arbitrary global user.
        if (account is null && accounts.Count == 1)
        {
            account = accounts[0];
            _logger.LogInformation("Azure SQL profile {ProfileId} reuses its sole previously signed-in account; the login hint differs from the cached account name.", _profileId);
        }
        _logger.LogInformation("Azure SQL profile {ProfileId}: cached account selected {AccountSelected}, login hint supplied {HasLoginHint}.",
            _profileId, account is not null, !string.IsNullOrWhiteSpace(parameters.UserId));
        AuthenticationResult result;
        try
        {
            result = await app.AcquireTokenSilent(scopes, account).ExecuteAsync().ConfigureAwait(false);
            _logger.LogInformation("Azure SQL profile {ProfileId} signed in silently.", _profileId);
        }
        catch (MsalUiRequiredException exception)
        {
            _logger.LogInformation("Azure SQL profile {ProfileId} requires interactive sign-in: MSAL error {ErrorCode}, classification {Classification}, claims required {ClaimsRequired}, correlation {CorrelationId}.",
                _profileId, exception.ErrorCode, exception.Classification, !string.IsNullOrWhiteSpace(exception.Claims), exception.CorrelationId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            result = await app.AcquireTokenInteractive(scopes)
                .WithClaims(exception.Claims)
                .WithLoginHint(parameters.UserId)
                .WithUseEmbeddedWebView(false)
                .WithCorrelationId(parameters.ConnectionId)
                .ExecuteAsync(timeout.Token).ConfigureAwait(false);
        }
        return new SqlAuthenticationToken(result.AccessToken, result.ExpiresOn);
    }

    private IPublicClientApplication CreateApplication(string authority)
    {
        var app = PublicClientApplicationBuilder.Create(ClientId)
            .WithAuthority(authority).WithRedirectUri("http://localhost").Build();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_identity + "\n" + authority)));
        var key = $"codebadger.azure-sql.msal.v1.{_profileId:N}.{hash}";
        app.UserTokenCache.SetBeforeAccessAsync(async args =>
        {
            try
            {
                var serialized = await AzureSqlSignInCacheStorage.GetAsync(key).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(serialized))
                    args.TokenCache.DeserializeMsalV3(Convert.FromBase64String(serialized));
            }
            catch (Exception exception)
            {
                _logger.LogWarning("Could not read Azure SQL sign-in cache for profile {ProfileId}: {ErrorType}: {Reason}", _profileId, exception.GetType().Name, exception.Message);
                // Secure storage may be unavailable. Keep the in-memory cache;
                // never fall back to writing refresh tokens in an unencrypted file.
            }
        });
        app.UserTokenCache.SetAfterAccessAsync(async args =>
        {
            if (!args.HasStateChanged) return;
            try
            {
                await AzureSqlSignInCacheStorage.SetAsync(key, Convert.ToBase64String(args.TokenCache.SerializeMsalV3())).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning("Could not persist Azure SQL sign-in cache for profile {ProfileId}: {ErrorType}: {Reason}. Sign-in cannot be reused after an app restart without secure storage.", _profileId, exception.GetType().Name, exception.Message);
            }
        });
        return app;
    }
}
