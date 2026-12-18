using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;
using SignerBridge.Core.Models;
using SignerBridge.Core.Security;
using SignerBridge.Host.Updates;

namespace SignerBridge.Host.Tray;

public sealed class TrayApplicationContext : ApplicationContext
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunValueName = "SignerBridge";

    private readonly NotifyIcon _notifyIcon;
    private readonly DpapiTokenStore _tokenStore;
    private readonly string _logsDirectory;
    private readonly string _version;
    private readonly IAutoUpdateCoordinator _updater;
    private readonly Func<Task> _shutdownHostAsync;
    private readonly SynchronizationContext? _uiSyncContext;
    private readonly ToolStripMenuItem _startupMenuItem;
    private readonly ToolStripMenuItem _updateStatusItem;
    private readonly ToolStripMenuItem _checkUpdateItem;

    private bool _exiting;

    public TrayApplicationContext(
        string version,
        string endpointUrl,
        DpapiTokenStore tokenStore,
        string logsDirectory,
        IAutoUpdateCoordinator updater,
        Func<Task> shutdownHostAsync)
    {
        _version = version;
        _tokenStore = tokenStore;
        _logsDirectory = logsDirectory;
        _updater = updater;
        _shutdownHostAsync = shutdownHostAsync;
        _uiSyncContext = SynchronizationContext.Current;

        var menu = new ContextMenuStrip();

        var versionItem = new ToolStripMenuItem($"ReFirma Invoker v{_version}")
        {
            Enabled = false,
            Font = new Font(menu.Font, FontStyle.Bold)
        };
        var statusItem = new ToolStripMenuItem($"Activo en {endpointUrl}") { Enabled = false };
        _updateStatusItem = new ToolStripMenuItem(FormatUpdateMenuText(_updater.Status)) { Enabled = false };

        var copyTokenItem = new ToolStripMenuItem("Copiar Token de Pairing", null, OnCopyToken);
        var openLogsItem = new ToolStripMenuItem("Abrir carpeta de logs", null, OnOpenLogs);
        _checkUpdateItem = new ToolStripMenuItem("Buscar actualizaciones", null, OnCheckUpdates);

        _startupMenuItem = new ToolStripMenuItem("Iniciar con Windows", null, OnToggleStartup)
        {
            Checked = IsAutoStartEnabled()
        };

        var exitItem = new ToolStripMenuItem("Salir", null, OnExit);

        menu.Items.Add(versionItem);
        menu.Items.Add(statusItem);
        menu.Items.Add(_updateStatusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(copyTokenItem);
        menu.Items.Add(openLogsItem);
        menu.Items.Add(_checkUpdateItem);
        menu.Items.Add(_startupMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        string tooltip = BuildTooltip(_version, _updater.Status);
        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = tooltip,
            ContextMenuStrip = menu,
            Visible = true
        };

        _updater.StatusChanged += OnUpdaterStatusChanged;
    }

    public void RequestShutdownFromBackground()
    {
        if (_uiSyncContext is not null)
        {
            _uiSyncContext.Post(_ => _ = ShutdownAndExitAsync(), null);
        }
        else
        {
            _ = ShutdownAndExitAsync();
        }
    }

    private void OnUpdaterStatusChanged(AutoUpdateStatus status)
    {
        void Apply()
        {
            if (_exiting) return;
            _updateStatusItem.Text = FormatUpdateMenuText(status);
            _notifyIcon.Text = BuildTooltip(_version, status);
            _checkUpdateItem.Enabled = status.State is not (AutoUpdateState.CHECKING or AutoUpdateState.DOWNLOADING or AutoUpdateState.INSTALLING);

            if (status.State == AutoUpdateState.WAITING_FOR_IDLE && !string.IsNullOrWhiteSpace(status.AvailableVersion))
            {
                _notifyIcon.ShowBalloonTip(
                    3000,
                    $"ReFirma Invoker v{_version}",
                    $"Actualización v{status.AvailableVersion} lista. Se aplicará al terminar la firma en curso.",
                    ToolTipIcon.Info);
            }
            else if (status.State == AutoUpdateState.INSTALLING && !string.IsNullOrWhiteSpace(status.AvailableVersion))
            {
                _notifyIcon.ShowBalloonTip(
                    2500,
                    $"ReFirma Invoker v{_version}",
                    $"Actualizando a v{status.AvailableVersion} y reiniciando...",
                    ToolTipIcon.Info);
            }
        }

        if (_uiSyncContext is not null)
            _uiSyncContext.Post(_ => Apply(), null);
        else
            Apply();
    }

    private async void OnCheckUpdates(object? sender, EventArgs e)
    {
        _checkUpdateItem.Enabled = false;
        try
        {
            var result = await _updater.CheckNowAsync();
            if (!_exiting && result.State == AutoUpdateState.UP_TO_DATE)
            {
                _notifyIcon.ShowBalloonTip(
                    2500,
                    $"ReFirma Invoker v{_version}",
                    result.Message,
                    ToolTipIcon.Info);
            }
            else if (!_exiting && result.State == AutoUpdateState.ERROR)
            {
                _notifyIcon.ShowBalloonTip(
                    3000,
                    $"ReFirma Invoker v{_version}",
                    result.Message,
                    ToolTipIcon.Warning);
            }
        }
        finally
        {
            if (!_exiting)
                _checkUpdateItem.Enabled = true;
        }
    }

    private void OnCopyToken(object? sender, EventArgs e)
    {
        string token = _tokenStore.GetOrCreateToken();
        Clipboard.SetText(token);
        _notifyIcon.ShowBalloonTip(2500, $"ReFirma Invoker v{_version}", "Token de pairing copiado al portapapeles.", ToolTipIcon.Info);
    }

    private void OnOpenLogs(object? sender, EventArgs e)
    {
        Directory.CreateDirectory(_logsDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = _logsDirectory,
            UseShellExecute = true
        });
    }

    private void OnToggleStartup(object? sender, EventArgs e)
    {
        bool enable = !_startupMenuItem.Checked;
        SetAutoStart(enable);
        _startupMenuItem.Checked = IsAutoStartEnabled();
    }

    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: false);
        return key?.GetValue(AppRunValueName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    private static void SetAutoStart(bool enable)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true)
                     ?? Registry.CurrentUser.CreateSubKey(RunRegistryKey, writable: true);
        if (enable)
        {
            string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
            key.SetValue(AppRunValueName, $"\"{exePath}\"");
        }
        else
        {
            key.DeleteValue(AppRunValueName, throwOnMissingValue: false);
        }
    }

    private async void OnExit(object? sender, EventArgs e)
    {
        await ShutdownAndExitAsync();
    }

    private async Task ShutdownAndExitAsync()
    {
        if (_exiting)
            return;
        _exiting = true;

        _updater.StatusChanged -= OnUpdaterStatusChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        try
        {
            await _shutdownHostAsync();
        }
        finally
        {
            ExitThread();
        }
    }

    private static string FormatUpdateMenuText(AutoUpdateStatus status) => status.State switch
    {
        AutoUpdateState.CHECKING => "Actualización: verificando...",
        AutoUpdateState.DOWNLOADING => $"Actualización: descargando v{status.AvailableVersion}...",
        AutoUpdateState.WAITING_FOR_IDLE => $"Actualización v{status.AvailableVersion} esperando fin de firma...",
        AutoUpdateState.INSTALLING => $"Instalando v{status.AvailableVersion}...",
        AutoUpdateState.UP_TO_DATE => "Actualización: al día",
        AutoUpdateState.DISABLED => "Actualización automática: desactivada",
        AutoUpdateState.ERROR => "Actualización: error en última verificación",
        _ => "Actualización automática: activa"
    };

    private static string BuildTooltip(string version, AutoUpdateStatus status)
    {
        string text = status.State == AutoUpdateState.WAITING_FOR_IDLE && !string.IsNullOrWhiteSpace(status.AvailableVersion)
            ? $"ReFirma Invoker v{version} (v{status.AvailableVersion} pendiente)"
            : $"ReFirma Invoker v{version}";

        // NotifyIcon.Text limit on Windows is 63 characters
        return text.Length <= 63 ? text : text[..63];
    }
}
