# Database connection crash — investigation handoff

## User-visible problem

Opening the repository **Database** tool and connecting to a SQL profile crashes the entire CodeBadger app. macOS shows the **“Send report to Apple”** crash dialog. This is not just a query failure or a Blazor component exception.

The user reports:

- MongoDB profiles connect and retrieve data successfully.
- The full app crash occurs when connecting to SQL.
- The failure has appeared recently, around the work on split editing in the code editor. This is a temporal correlation only; no causal link to editor split code has been established.
- Earlier, the user saw the debugger stop at `await DatabaseWorkspace.GetDatabasesAsync(candidate, password, _lifetime.Token)` in `RepositorySqlEditor.ConnectAsync`.

## Crash report details supplied by the user

- App: `com.local.codebadger.debug`, version `1.0.4 (1)`.
- Architecture: ARM64, Apple M4 Pro.
- OS: macOS 26.7.3.
- App had been running approximately 13 minutes before the report timestamp.
- Native termination: `EXC_BAD_ACCESS (SIGSEGV)`, invalid address `0x4`, on the main thread.
- Top frames are in CoreCLR:
  - `ReadyToRunInfo::ReadyToRunInfo`
  - `ReadyToRunInfo::Initialize`
  - `Module::Initialize` / `Module::LoadAssembly`
  - CoreCLR class/type loading and interpreter compilation (`InterpCompiler`, `CILInterp`).
- The bundle contains `CodeBadger.r2r.dylib` and `libcoreclr.dylib`.
- The process includes `libvsdbgremotecoreclrtarget.dylib` and CoreCLR debugger transport threads.

The dump does **not** show a managed exception, SQL exception, MongoDB exception, profile data, or a useful managed application stack. A SIGSEGV/native runtime crash can bypass C# `catch` blocks and managed logging.

## Relevant current code path

- Database tool selection and component creation are in `Components/Shared/RepositoryWorkspace.razor` (`SelectTool`, `_databaseToolOpened`, and the `RepositorySqlEditorPage` region).
- `RepositorySqlEditor.OnInitializedAsync` in `Components/Shared/RepositorySqlEditor.razor` restores saved SQL editor sessions and reconnects saved profiles using `ConnectAsync(profile, false, savedConnection)`. Therefore opening the Database tool can also initiate SQL connections from saved session state.
- `ConnectAsync` obtains the password and calls `DatabaseWorkspace.GetDatabasesAsync`.
- `DatabaseWorkspaceService.GetDatabasesAsync` in `Services/DatabaseWorkspaceService.cs` has separate branches:
  - MongoDB calls `MongoClient.ListDatabaseNamesAsync`.
  - SQL Server/Azure SQL creates a `Microsoft.Data.SqlClient.SqlConnection`, calls `OpenAsync`, then executes the database list query.
- The repository currently targets `net11.0-maccatalyst` on macOS.
- The project references `Microsoft.Data.SqlClient` 6.1.3 and MongoDB.Driver 3.5.0. SQL code is therefore the stronger suspect than a general database UI/session failure, but a runtime/ReadyToRun interaction is not ruled out.

## Diagnostic changes currently present

The current worktree has uncommitted diagnostic changes in:

- `Components/Shared/RepositorySqlEditor.razor`: the connection failure catch logs the profile id/name, engine, endpoint, database, complete exception, inner exceptions, and stack trace; the UI status includes the profile name and shows a snackbar.
- `Services/DatabaseWorkspaceService.cs`: `GetDatabasesAsync` wraps errors with profile/engine/endpoint/database context while preserving the original exception as `InnerException`.
- `Services/LocalizationService.cs`: translation for `Could not connect to {0}: {1}`.

These changes compile. They improve managed-exception diagnostics; they are **not expected to capture a native process crash** if CoreCLR faults before returning from `OpenAsync`.

## Investigation attempted / conclusions

- An exploratory upgrade to SqlClient 7.1.2 was considered based on an upstream Windows-SNI initialization fix. It was not retained: the documented fix targets Unix on .NET 8/.NET 9, while this app targets .NET 11 Mac Catalyst, and the upgrade changes Entra authentication APIs. No evidence yet ties this crash to that SqlClient issue.
- Do not infer that split-pane edits caused this from timing alone. The editor UI and SQL editor are separate components. The SQL driver path may simply be where a CoreCLR assembly-loading issue becomes visible.
- MongoDB succeeding is useful evidence: the database tool, profile/session restore, network stack, and some async DB operations work. It narrows the trigger toward SQL-only code/assembly loading, but does not prove the SQL provider is the root cause.
- The earlier `ExecutionEngineException` shown in the IDE and the supplied Apple crash report are not necessarily the same failure. The crash report is a native `EXC_BAD_ACCESS` in CoreCLR ReadyToRun/type loading, not a reported managed `ExecutionEngineException`.

## Suggested next steps for the new branch

1. Reproduce with a SQL Server profile and Azure SQL profile separately, if available. Record whether the crash is immediate and whether connecting with SQL authentication versus Entra authentication changes it.
2. Run the same built `.app` from Finder/`open -n` without attaching VS Code/Rider debugger. The crash report includes debugger components, so compare debugger vs non-debugger behavior. User has not yet confirmed this test.
3. Capture `dotnet --info`, installed .NET 11 runtime/workload versions, build configuration, RID (`maccatalyst-arm64`), and whether the failing app is a fresh build or an older installed bundle.
4. Try a minimal standalone Mac Catalyst repro that only references the current SqlClient version and calls `SqlConnection.OpenAsync`; test it against the same server/profile. Do not use the full editor UI as the only reproduction.
5. If logging works before the native crash, capture the new full exception. If it still terminates natively, use a debugger/native crash dump and identify the assembly being loaded at the point of `ReadyToRunInfo` initialization.
6. Compare build artifacts / R2R settings and the current .NET 11 runtime with a minimal MAUI project. The native frame is in ReadyToRun loading and the app uses CoreCLR interpreter frames; investigate runtime/build-artifact compatibility before changing database UI lifecycle code.
7. Keep fixes narrow and evidence-based. Avoid changing SQL authentication, package versions, or editor split behavior until a reproducer establishes which layer causes the fault.

## Validation of the diagnostic-only changes

`dotnet build CodeBadger.csproj --no-restore -p:EnableCodeSigning=false -v:q -clp:ErrorsOnly` succeeds. `git diff --check` is clean. No interactive reproduction was possible in this environment.
