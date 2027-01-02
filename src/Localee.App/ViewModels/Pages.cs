namespace Localee.App.ViewModels;

public abstract class PageViewModelBase
{
    public MainViewModel Main { get; }
    public string Key { get; }

    protected PageViewModelBase(MainViewModel main, string key)
    {
        Main = main;
        Key = key;
    }
}

public sealed class StatusPage : PageViewModelBase
{
    public StatusPage(MainViewModel main) : base(main, "status") { }
}

public sealed class EnvironmentLogsPage : PageViewModelBase
{
    public EnvironmentLogsPage(MainViewModel main) : base(main, "logs") { }
}

public sealed class EnvironmentDeployPage : PageViewModelBase
{
    public EnvironmentDeployPage(MainViewModel main) : base(main, "deploy") { }
}

public sealed class EnvironmentParametersPage : PageViewModelBase
{
    public EnvironmentParametersPage(MainViewModel main) : base(main, "parameters") { }
}

public sealed class EnvironmentAuditPage : PageViewModelBase
{
    public EnvironmentAuditPage(MainViewModel main) : base(main, "audit") { }
}

public sealed class SecretsVaultPage : PageViewModelBase
{
    public SecretsVaultPage(MainViewModel main) : base(main, "secrets") { }
}

public sealed class OperationsPage : PageViewModelBase
{
    public OperationsPage(MainViewModel main) : base(main, "operations") { }
}

public sealed class SettingsPage : PageViewModelBase
{
    public SettingsPage(MainViewModel main) : base(main, "settings") { }
}

public sealed class ServerDetailPage : PageViewModelBase
{
    public ServerDetailPage(MainViewModel main) : base(main, "server") { }
}
