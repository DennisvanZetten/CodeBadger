using CodeBadger.Services;
using Microsoft.Data.SqlClient;

var provider = new FakeProvider();
var session = new AzureSqlTokenSession("person@example.com", provider);
var master = new Parameters("master", "https://tenant.example/one", "https://database.windows.net/");
var target = new Parameters("target", "https://tenant.example/one", "https://database.windows.net/");
var first = await session.Callback(master, CancellationToken.None);
var second = await session.Callback(target, CancellationToken.None);
Assert(ReferenceEquals(first, second) && provider.Calls == 1, "Database switches must reuse the token.");
var connectionString = new SqlConnectionStringBuilder { DataSource = "example", InitialCatalog = "master", UserID = "person@example.com" };
using var connection = new SqlConnection(connectionString.ConnectionString) { AccessTokenCallback = session.Callback };
Assert(ReferenceEquals(connection.AccessTokenCallback, session.Callback), "A stable callback must be accepted for SqlClient pooling.");
Assert(provider.LastParameters?.AuthenticationMethod == SqlAuthenticationMethod.ActiveDirectoryInteractive &&
    provider.LastParameters.UserId == "person@example.com", "The interactive identity must be retained.");

var otherTenant = new Parameters("target", "https://tenant.example/two", "https://database.windows.net/");
await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => session.Callback(otherTenant, CancellationToken.None)));
Assert(provider.Calls == 2, "Concurrent requests must share one token acquisition per authority and resource.");
await session.Callback(new Parameters("target", "https://tenant.example/one", "https://other-resource/"), CancellationToken.None);
Assert(provider.Calls == 3, "Different resources must not share a token.");
var otherUser = new AzureSqlTokenSession("other@example.com", provider);
await otherUser.Callback(master, CancellationToken.None);
Assert(provider.Calls == 4 && provider.LastParameters?.UserId == "other@example.com", "Identities must remain isolated.");

var expiredProvider = new FakeProvider { ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(1) };
var expiringSession = new AzureSqlTokenSession("person@example.com", expiredProvider);
await expiringSession.Callback(master, CancellationToken.None);
await expiringSession.Callback(target, CancellationToken.None);
Assert(expiredProvider.Calls == 2, "Nearly expired tokens must be renewed.");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
try
{
    await session.Callback(master, cancelled.Token);
    throw new Exception("Cancellation was ignored.");
}
catch (OperationCanceledException) { }
Console.WriteLine("Azure SQL token reuse, isolation, renewal and cancellation passed.");

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class Parameters : SqlAuthenticationParameters
{
    public Parameters(string database, string authority, string resource)
        : base(SqlAuthenticationMethod.NotSpecified, "server", database, resource, authority, "", "", Guid.NewGuid(), 15) { }
}

sealed class FakeProvider : SqlAuthenticationProvider
{
    public int Calls { get; private set; }
    public SqlAuthenticationParameters? LastParameters { get; private set; }
    public DateTimeOffset ExpiresOn { get; set; } = DateTimeOffset.UtcNow.AddHours(1);
    public override bool IsSupported(SqlAuthenticationMethod authenticationMethod) => true;
    public override async Task<SqlAuthenticationToken> AcquireTokenAsync(SqlAuthenticationParameters parameters)
    {
        Calls++;
        LastParameters = parameters;
        await Task.Yield();
        return new SqlAuthenticationToken($"test-token-{Calls}", ExpiresOn);
    }
}
