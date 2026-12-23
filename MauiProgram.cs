using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using CodeBadger.Services;

namespace CodeBadger;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
#if MACCATALYST
		MacCatalystEnvironment.ConfigureProcessPath();
#endif
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
			});

		builder.Services.AddMauiBlazorWebView();
		builder.Services.AddMudServices(configuration =>
		{
			configuration.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomLeft;
			configuration.SnackbarConfiguration.VisibleStateDuration = 1000;
			configuration.SnackbarConfiguration.HideTransitionDuration = 150;
		});
		builder.Services.AddSingleton<LocalizationService>();
		builder.Services.AddSingleton<WindowTitleBarService>();
		builder.Services.AddSingleton<RepositoryDetachedWindowService>();
		builder.Services.AddSingleton<LauncherSettingsService>();
		builder.Services.AddSingleton<RepositoryEditorService>();
		builder.Services.AddSingleton<DatabaseWorkspaceService>();
		builder.Services.AddSingleton<RepositoryEditorSessionService>();
		builder.Services.AddSingleton<RepositorySqlEditorSessionService>();
		builder.Services.AddSingleton<RepositorySqlAiSessionStore>();
		builder.Services.AddSingleton<RepositorySqlQueryHistoryService>();
		builder.Services.AddSingleton<RepositoryAnalysisService>();
		builder.Services.AddSingleton<LocalRepositoryTaskService>();
		builder.Services.AddSingleton<GlobalAutomationService>();
		builder.Services.AddSingleton<RepositorySqlEditorPreferencesService>();
		builder.Services.AddSingleton<RepositorySqlResultsShareBridge>();
		builder.Services.AddSingleton<RepositoryDatabaseHandoffBridge>();
		builder.Services.AddSingleton<RepositorySqlResultsExportService>();
		builder.Services.AddSingleton<ApplicationLogService>(services =>
			new ApplicationLogService(() => services.GetRequiredService<LauncherSettingsService>()));
		builder.Services.AddSingleton<ILoggerProvider>(services => services.GetRequiredService<ApplicationLogService>());
		builder.Logging.SetMinimumLevel(LogLevel.Trace);
		builder.Logging.AddFilter((category, _) =>
			category?.StartsWith("Microsoft.", StringComparison.Ordinal) != true &&
			category?.StartsWith("System.", StringComparison.Ordinal) != true);
		builder.Services.AddSingleton<IdeaListService>();
		builder.Services.AddSingleton<PowerShellLauncher>();
		builder.Services.AddSingleton<WindowsTerminalSessionService>();
		builder.Services.AddSingleton<RepositoryProjectDetectionService>();
		builder.Services.AddSingleton<DotNetTestRunnerService>();
		builder.Services.AddSingleton<WindowsSandboxSessionService>();
		builder.Services.AddSingleton<MacSandboxHelperService>();
		builder.Services.AddSingleton<MacSandboxSessionLifetime>();
		builder.Services.AddSingleton<MacSandboxTestSessionService>();
		builder.Services.AddSingleton<MacSandboxSessionService>();
		builder.Services.AddSingleton<SandboxPermissionService>();
		builder.Services.AddSingleton<SandboxNetworkBroker>();
		builder.Services.AddSingleton<SandboxApprovalService>();
		builder.Services.AddSingleton<SandboxOpenCodeProviderService>();
		builder.Services.AddSingleton<OpenCodeActivityService>();
		builder.Services.AddSingleton<ICodeBadgerAgentInteractionProvider, OpenCodeAgentInteractionProvider>();
		builder.Services.AddSingleton<CodeBadgerCliAgentRunner>();
		builder.Services.AddSingleton<ICodeBadgerAgentConnector, ClaudeCodeAgentConnector>();
		builder.Services.AddSingleton<ICodeBadgerAgentConnector, CodexAgentConnector>();
		builder.Services.AddSingleton<ICodeBadgerAgentConnector, HermesAgentConnector>();
		builder.Services.AddSingleton<CodeBadgerTerminalStateService>();
		builder.Services.AddSingleton<CodeBadgerSlackSessionService>();
		builder.Services.AddSingleton<SessionShareService>();
		builder.Services.AddSingleton<SlackNotificationService>();
		builder.Services.AddSingleton<AgentSessionNotificationService>();
		builder.Services.AddSingleton<GitBranchService>();
		builder.Services.AddSingleton<GitActivityService>();
		builder.Services.AddSingleton<GroupGitPreloadService>();
		builder.Services.AddSingleton<GitHostService>();
		builder.Services.AddSingleton<TicketMcpService>();
		builder.Services.AddSingleton<RepositoryFolderPicker>();
		builder.Services.AddSingleton<AiCommitMessageService>();
		builder.Services.AddSingleton<AgentConfigService>();
		builder.Services.AddSingleton<CodexConfigService>();
		builder.Services.AddSingleton<ClaudeRepositoryConfigService>();
		builder.Services.AddSingleton<OpenCodeRepositoryConfigService>();
		builder.Services.AddSingleton<StartupDetectionService>();
		builder.Services.AddSingleton<AgentUpdateService>();
		builder.Services.AddSingleton<UpdateService>();

#if DEBUG
		builder.Services.AddBlazorWebViewDeveloperTools();
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
