using Localee.App.ViewModels;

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

public sealed class DashboardPage : PageViewModelBase
{
    public DashboardPage(MainViewModel main) : base(main, "dashboard") { }
}

public sealed class InventoryPage : PageViewModelBase
{
    public InventoryPage(MainViewModel main) : base(main, "inventory") { }
}

public sealed class DeployPage : PageViewModelBase
{
    public DeployPage(MainViewModel main) : base(main, "deploy") { }
}

public sealed class ControlPage : PageViewModelBase
{
    public ControlPage(MainViewModel main) : base(main, "control") { }
}

public sealed class ConfigNginxPage : PageViewModelBase
{
    public ConfigNginxPage(MainViewModel main) : base(main, "config") { }
}

public sealed class CertsDnsPage : PageViewModelBase
{
    public CertsDnsPage(MainViewModel main) : base(main, "certs") { }
}

public sealed class BackupsDbPage : PageViewModelBase
{
    public BackupsDbPage(MainViewModel main) : base(main, "backups") { }
}

public sealed class BootstrapFleetPage : PageViewModelBase
{
    public BootstrapFleetPage(MainViewModel main) : base(main, "bootstrap") { }
}

public sealed class SecretsVaultPage : PageViewModelBase
{
    public SecretsVaultPage(MainViewModel main) : base(main, "secrets") { }
}

public sealed class AuditSettingsPage : PageViewModelBase
{
    public AuditSettingsPage(MainViewModel main) : base(main, "audit") { }
}
