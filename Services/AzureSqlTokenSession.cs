using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;

namespace CodeBadger.Services;

// One callback belongs to one profile identity. Database names deliberately do
// not participate in the token cache key: Azure SQL tokens target the resource,
// while the server still checks access to each database when it is opened.
public sealed class AzureSqlTokenSession
{
    private readonly SqlAuthenticationProvider _provider;
    private readonly string _userName;
    private readonly ConcurrentDictionary<(string Authority, string Resource), Entry> _entries = new();
    private readonly SemaphoreSlim _acquisitionGate = new(1, 1);

    public AzureSqlTokenSession(string userName, SqlAuthenticationProvider provider)
    {
        _userName = userName;
        _provider = provider;
        Callback = AcquireAsync;
    }

    public Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> Callback { get; }

    private async Task<SqlAuthenticationToken> AcquireAsync(SqlAuthenticationParameters parameters, CancellationToken cancellationToken)
    {
        await _acquisitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = _entries.GetOrAdd((parameters.Authority, parameters.Resource), static _ => new Entry());
            if (entry.Token is { } token && token.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                return token;

            var interactiveParameters = new InteractiveParameters(parameters, _userName);
            cancellationToken.ThrowIfCancellationRequested();
            token = await _provider.AcquireTokenAsync(interactiveParameters).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            entry.Token = token;
            return token;
        }
        finally
        {
            _acquisitionGate.Release();
        }
    }

    private sealed class Entry
    {
        public SqlAuthenticationToken? Token { get; set; }
    }

    private sealed class InteractiveParameters : SqlAuthenticationParameters
    {
        public InteractiveParameters(SqlAuthenticationParameters source, string userName)
            : base(SqlAuthenticationMethod.ActiveDirectoryInteractive, source.ServerName, source.DatabaseName,
                source.Resource, source.Authority, userName, string.Empty, source.ConnectionId, source.ConnectionTimeout) { }
    }
}
