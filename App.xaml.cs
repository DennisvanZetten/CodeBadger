namespace CodeBadger;

public partial class App : Application
{
	private readonly Services.WindowTitleBarService _titleBar;
	private readonly Services.RepositoryDetachedWindowService _detachedWindows;

	public App(Services.WindowTitleBarService titleBar, Services.RepositoryDetachedWindowService detachedWindows)
	{
		InitializeComponent();
		_titleBar = titleBar;
		_detachedWindows = detachedWindows;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
#if DEBUG
		const string title = "CodeBadger [DEBUG]";
#else
		const string title = "CodeBadger";
#endif
		var window = new Window(new MainPage()) { Title = title };
		_titleBar.Configure(window);
		window.Destroying += (_, _) => _detachedWindows.CloseUtilityWindows();
		return window;
	}
}
