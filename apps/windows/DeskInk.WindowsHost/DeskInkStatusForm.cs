using DeskInk.Core.Input;
using DeskInk.Core.Protocol;

namespace DeskInk.WindowsHost;

public sealed class DeskInkStatusForm : Form
{
    private static readonly Color Background = Color.FromArgb(17, 20, 24);
    private static readonly Color Surface = Color.FromArgb(26, 31, 36);
    private static readonly Color InputBackground = Color.FromArgb(34, 41, 48);
    private static readonly Color BorderSubtle = Color.FromArgb(55, 65, 75);
    private static readonly Color TextPrimary = Color.FromArgb(244, 246, 248);
    private static readonly Color TextMuted = Color.FromArgb(156, 167, 178);
    private static readonly Color Connected = Color.FromArgb(74, 222, 128);
    private static readonly Color Disconnected = Color.FromArgb(148, 163, 184);
    private static readonly Color Accent = Color.FromArgb(101, 209, 165);
    private static readonly Color WarningBg = Color.FromArgb(66, 38, 22);
    private static readonly Color WarningText = Color.FromArgb(253, 186, 116);

    private readonly DeskInkHost _host;
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 250 };
    private readonly NotifyIcon _trayIcon;
    private readonly Label _status = ValueLabel(15);
    private readonly Label _warningBanner = new();
    private readonly Label _transport = ValueLabel();
    private readonly Label _session = ValueLabel();
    private readonly Label _adbStatus = ValueLabel(9.5F);
    private readonly Button _adbRetryButton;
    private readonly Label _lanInfo = ValueLabel(9.5F);
    private readonly Button _lanToggleButton;
    private readonly Label _lanCode = new();
    private readonly Button _startPairingButton;
    private readonly Button _copyCodeButton;
    private readonly Label _lanDevices = ValueLabel(9.5F);
    private readonly Button _revokeDevicesButton;
    private readonly ComboBox _monitorCombo = DarkComboBox();
    private readonly ComboBox _aspectModeCombo = DarkComboBox();
    private readonly ComboBox _alignmentCombo = DarkComboBox();
    private readonly ComboBox _regionPresetCombo = DarkComboBox();
    private readonly Panel _customRegionRow = new();
    private readonly NumericUpDown _regionLeft = PercentInput(0, 95);
    private readonly NumericUpDown _regionTop = PercentInput(0, 95);
    private readonly NumericUpDown _regionWidth = PercentInput(5, 100);
    private readonly NumericUpDown _regionHeight = PercentInput(5, 100);
    private readonly Label _effectiveArea = ValueLabel(9.5F);
    private readonly Label _output = ValueLabel();
    private readonly Label _activity = ValueLabel();
    private readonly Label _metrics = ValueLabel();
    private readonly Button _copyDiagnosticsButton;

    private string[] _knownMonitors = [];
    private CoordinateMappingSettings? _lastSyncedMapping;
    private string? _uiFeedbackError;
    private bool _syncingControls;
    private bool _exitRequested;

    public DeskInkStatusForm(DeskInkHost host)
    {
        _host = host;
        Text = "DeskInk 1.0";
        BackColor = Background;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.5F);
        ClientSize = new Size(560, 710);
        MinimumSize = new Size(520, 620);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.Sizable;

        _adbRetryButton = ActionButton("Preparar USB", (_, _) => RetryAdbSetup());
        _lanToggleButton = ActionButton("Ativar LAN", (_, _) => ToggleLan());
        _startPairingButton = ActionButton("Gerar PIN", (_, _) => StartLanPairing());
        _copyCodeButton = ActionButton("Copiar PIN", (_, _) => CopyLanCode());
        _revokeDevicesButton = ActionButton("Revogar", (_, _) => RevokeTrustedDevices());
        _copyDiagnosticsButton = ActionButton("Copiar diagnóstico", (_, _) => CopyDiagnostics());

        _lanCode.AutoSize = true;
        _lanCode.Font = new Font("Consolas", 12F, FontStyle.Bold);
        _lanCode.ForeColor = Accent;

        _warningBanner.AutoSize = false;
        _warningBanner.Dock = DockStyle.Top;
        _warningBanner.BackColor = WarningBg;
        _warningBanner.ForeColor = WarningText;
        _warningBanner.Padding = new Padding(12, 8, 12, 8);
        _warningBanner.Font = new Font("Segoe UI Semibold", 9F);
        _warningBanner.Visible = false;
        _warningBanner.Height = 46;

        InitializeMappingControls();
        Controls.Add(BuildLayout());

        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Abrir DeskInk", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Preparar USB (ADB)", null, (_, _) => RetryAdbSetup());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Sair", null, (_, _) => ExitApplication());
        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "DeskInk",
            ContextMenuStrip = trayMenu,
            Visible = true,
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        _refreshTimer.Tick += (_, _) => RefreshStatus();
        _refreshTimer.Start();
        RefreshStatus();
        FormClosing += OnFormClosing;
        FormClosed += (_, _) =>
        {
            _refreshTimer.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            trayMenu.Dispose();
        };
    }

    public void ExitApplication()
    {
        _exitRequested = true;
        Close();
    }

    private void InitializeMappingControls()
    {
        _aspectModeCombo.Items.AddRange([
            "Preencher tela (esticar)",
            "Preservar proporção (barras no tablet)",
            "Preservar proporção (barras no monitor)",
        ]);
        _alignmentCombo.Items.AddRange([
            "Centralizado",
            "Início (esquerda / topo)",
            "Fim (direita / base)",
        ]);
        _regionPresetCombo.Items.AddRange([
            "Monitor inteiro (100%)",
            "Metade esquerda (50%)",
            "Metade direita (50%)",
            "Centro 80%",
            "Personalizada",
        ]);

        _monitorCombo.SelectedIndexChanged += (_, _) => OnMonitorChanged();
        _aspectModeCombo.SelectedIndexChanged += (_, _) => OnMappingControlsChanged();
        _alignmentCombo.SelectedIndexChanged += (_, _) => OnMappingControlsChanged();
        _regionPresetCombo.SelectedIndexChanged += (_, _) => OnRegionPresetChanged();
    }

    private Control BuildLayout()
    {
        var scrollHost = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Background,
            Padding = new Padding(22, 18, 22, 18),
        };

        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Background,
            ColumnCount = 1,
            RowCount = 6,
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var heading = new Panel { Dock = DockStyle.Fill, Height = 72, Margin = new Padding(0, 0, 0, 8) };
        heading.Controls.Add(new Label
        {
            Text = "DeskInk 1.0",
            Font = new Font("Segoe UI Semibold", 22F),
            ForeColor = TextPrimary,
            AutoSize = true,
            Location = new Point(0, 0),
        });
        _status.Location = new Point(2, 42);
        heading.Controls.Add(_status);
        stack.Controls.Add(heading, 0, 0);

        stack.Controls.Add(_warningBanner, 0, 1);

        var adbRow = InlineActionRow(_adbStatus, _adbRetryButton);
        var lanInfoRow = InlineActionRow(_lanInfo, _lanToggleButton);
        var lanCodeRow = InlineTwoActionRow(_lanCode, _startPairingButton, _copyCodeButton);
        var lanDevicesRow = InlineActionRow(_lanDevices, _revokeDevicesButton);
        stack.Controls.Add(BuildSection(
            "CONEXÃO",
            ("Transporte", _transport),
            ("Sessão", _session),
            ("USB / ADB", adbRow),
            ("LAN (opt-in)", lanInfoRow),
            ("PIN pareamento", lanCodeRow),
            ("Dispositivos LAN", lanDevicesRow)), 0, 2);

        BuildCustomRegionRow();
        stack.Controls.Add(BuildSection(
            "PROPORÇÃO E REGIÃO ATIVA",
            ("Monitor alvo", _monitorCombo),
            ("Proporção", _aspectModeCombo),
            ("Alinhamento", _alignmentCombo),
            ("Região ativa", _regionPresetCombo),
            ("Área (%)", _customRegionRow),
            ("Área mapeada", _effectiveArea),
            ("Modo ativo", _output)), 0, 3);

        stack.Controls.Add(BuildSection(
            "DIAGNÓSTICO",
            ("Última entrada", _activity),
            ("Tráfego", _metrics)), 0, 4);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0, 4, 0, 4),
        };
        actions.Controls.Add(ActionButton("Sair", (_, _) => ExitApplication()));
        actions.Controls.Add(ActionButton("Ocultar", (_, _) => HideToTray()));
        actions.Controls.Add(_copyDiagnosticsButton);
        stack.Controls.Add(actions, 0, 5);

        scrollHost.Controls.Add(stack);
        return scrollHost;
    }

    private void BuildCustomRegionRow()
    {
        _customRegionRow.Dock = DockStyle.Fill;
        _customRegionRow.Height = 32;
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = Padding.Empty,
        };
        flow.Controls.Add(MiniLabel("X"));
        flow.Controls.Add(_regionLeft);
        flow.Controls.Add(MiniLabel("Y"));
        flow.Controls.Add(_regionTop);
        flow.Controls.Add(MiniLabel("L"));
        flow.Controls.Add(_regionWidth);
        flow.Controls.Add(MiniLabel("A"));
        flow.Controls.Add(_regionHeight);
        var applyButton = ActionButton("Aplicar", (_, _) => ApplyCustomRegion());
        applyButton.Height = 26;
        applyButton.Margin = new Padding(6, 1, 0, 0);
        flow.Controls.Add(applyButton);
        _customRegionRow.Controls.Add(flow);
    }

    private static Control InlineActionRow(Control content, Button action)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty,
            Height = 34,
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        content.Dock = DockStyle.Fill;
        if (content is Label label) label.TextAlign = ContentAlignment.MiddleLeft;
        action.Height = 28;
        action.Margin = new Padding(8, 3, 0, 3);
        row.Controls.Add(content, 0, 0);
        row.Controls.Add(action, 1, 0);
        return row;
    }

    private static Control InlineTwoActionRow(Control content, Button firstAction, Button secondAction)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            Margin = Padding.Empty,
            Height = 34,
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        content.Dock = DockStyle.Fill;
        if (content is Label label) label.TextAlign = ContentAlignment.MiddleLeft;
        firstAction.Height = 28;
        firstAction.Margin = new Padding(8, 3, 0, 3);
        secondAction.Height = 28;
        secondAction.Margin = new Padding(6, 3, 0, 3);
        row.Controls.Add(content, 0, 0);
        row.Controls.Add(firstAction, 1, 0);
        row.Controls.Add(secondAction, 2, 0);
        return row;
    }

    private static Control BuildSection(string title, params (string Name, Control Control)[] rows)
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Surface,
            Padding = new Padding(14, 10, 14, 10),
            ColumnCount = 2,
            RowCount = rows.Length + 1,
            Margin = new Padding(0, 0, 0, 10),
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 124));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var headerLabel = new Label
        {
            Text = title,
            ForeColor = TextMuted,
            Font = new Font("Segoe UI Semibold", 8.5F),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6),
        };
        panel.Controls.Add(headerLabel, 0, 0);
        panel.SetColumnSpan(headerLabel, 2);

        for (var index = 0; index < rows.Length; index++)
        {
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.Controls.Add(new Label
            {
                Text = rows[index].Name,
                ForeColor = TextMuted,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 3, 6, 3),
            }, 0, index + 1);
            var control = rows[index].Control;
            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(0, 3, 0, 3);
            if (control is Label valueLabel) valueLabel.TextAlign = ContentAlignment.MiddleLeft;
            panel.Controls.Add(control, 1, index + 1);
        }
        return panel;
    }

    private static Label ValueLabel(float size = 9.5F) => new()
    {
        AutoSize = true,
        Font = new Font("Segoe UI Semibold", size),
        ForeColor = TextPrimary,
    };

    private static Label MiniLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = TextMuted,
        Margin = new Padding(2, 6, 2, 0),
    };

    private static ComboBox DarkComboBox() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        FlatStyle = FlatStyle.Flat,
        BackColor = InputBackground,
        ForeColor = TextPrimary,
        Font = new Font("Segoe UI", 9.5F),
    };

    private static NumericUpDown PercentInput(int minimum, int maximum) => new()
    {
        Minimum = minimum,
        Maximum = maximum,
        Value = maximum == 100 ? 100 : 0,
        Width = 48,
        BackColor = InputBackground,
        ForeColor = TextPrimary,
        BorderStyle = BorderStyle.FixedSingle,
        Margin = new Padding(0, 2, 4, 0),
    };

    private static Button ActionButton(string text, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Height = 34,
            Padding = new Padding(10, 0, 10, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Surface,
            ForeColor = TextPrimary,
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 4, 0, 4),
        };
        button.FlatAppearance.BorderColor = BorderSubtle;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(37, 44, 51);
        button.Click += onClick;
        return button;
    }

    private void RefreshStatus()
    {
        try
        {
            var snapshot = _host.GetStatusSnapshot();
            _status.Text = snapshot.Connected ? "●  Conectado" : "●  Aguardando conexão";
            _status.ForeColor = snapshot.Connected ? Connected : Disconnected;
            _transport.Text = snapshot.Transport switch
            {
                HostTransportKind.UsbAdb => "USB / ADB",
                HostTransportKind.Lan => "LAN autenticada",
                _ => "Nenhum",
            };
            _session.Text = snapshot.SessionId is { } session ? session.ToString("X16") : "—";
            _adbStatus.Text = snapshot.AdbStatus;

            if (snapshot.LanEnabled)
            {
                _lanToggleButton.Text = "Desativar LAN";
                _lanInfo.Text = snapshot.LanAddresses.Count > 0
                    ? string.Join("  •  ", snapshot.LanAddresses)
                    : "Aguardando rede local";
                if (snapshot.LanPairingWindowOpen &&
                    _host.TryGetActiveLanPairingPin(out var activePin, out var remaining))
                {
                    _lanCode.Text = $"{activePin} ({remaining}s)";
                    _copyCodeButton.Enabled = true;
                }
                else
                {
                    _lanCode.Text = "Fechado (clique em Gerar PIN)";
                    _copyCodeButton.Enabled = false;
                }
                _startPairingButton.Enabled = true;
            }
            else
            {
                _lanToggleButton.Text = "Ativar LAN";
                _lanInfo.Text = snapshot.LanError ?? "Desativada (USB ativo por padrão)";
                _lanCode.Text = "—";
                _startPairingButton.Enabled = false;
                _copyCodeButton.Enabled = false;
            }

            var trustedLabel = snapshot.TrustedLanClientCount switch
            {
                0 => "Nenhum pareado",
                1 => "1 dispositivo pareado",
                _ => $"{snapshot.TrustedLanClientCount} dispositivos pareados",
            };
            var identitySuffix = string.IsNullOrWhiteSpace(snapshot.LanIdentityCode)
                ? string.Empty
                : $"  •  ID {snapshot.LanIdentityCode}";
            var connectedSuffix = string.IsNullOrWhiteSpace(snapshot.ConnectedLanClientName)
                ? string.Empty
                : $"  •  ativo: {snapshot.ConnectedLanClientName}";
            _lanDevices.Text = $"{trustedLabel}{identitySuffix}{connectedSuffix}";
            _revokeDevicesButton.Enabled = snapshot.TrustedLanClientCount > 0;

            SyncMonitorDropdown(snapshot.MonitorIndex);
            SyncMappingControls(snapshot.MappingSettings);

            var dest = snapshot.EffectiveDestination;
            var tabletText = snapshot.TabletSurface is { IsValid: true } tablet
                ? $"  (tablet {tablet.Width}×{tablet.Height})"
                : string.Empty;
            _effectiveArea.Text = $"{dest.Width} × {dest.Height} px em ({dest.Left}, {dest.Top}){tabletText}";

            _output.Text = snapshot.OutputMode switch
            {
                DeskInkOutputMode.Mouse => "Cursor / scroll",
                DeskInkOutputMode.SyntheticPen => snapshot.PenAvailable
                    ? "Caneta Windows"
                    : "Caneta Windows (indisponível)",
                DeskInkOutputMode.Overlay => "Overlay",
                _ => snapshot.OutputMode.ToString(),
            };
            _activity.Text = snapshot.LastInputMillisecondsAgo is { } elapsed
                ? elapsed < 1000 ? $"há {elapsed:0} ms" : $"há {elapsed / 1000:0.0} s"
                : "Nenhuma amostra recebida";
            _metrics.Text = $"{snapshot.Frames:N0} frames  •  {snapshot.Samples:N0} amostras";
            _trayIcon.Text = snapshot.Connected ? "DeskInk — Conectado" : "DeskInk — Aguardando conexão";

            var warning = _uiFeedbackError ?? snapshot.LastError ?? snapshot.LanError;
            _warningBanner.Visible = !string.IsNullOrWhiteSpace(warning);
            if (_warningBanner.Visible) _warningBanner.Text = $"⚠  {warning}";
        }
        catch (Exception exception)
        {
            _warningBanner.Visible = true;
            _warningBanner.Text = $"⚠  Falha ao atualizar status: {exception.Message}";
        }
    }

    private void SyncMonitorDropdown(byte activeMonitorIndex)
    {
        var monitors = MouseInputController.DescribeMonitors().ToArray();
        if (monitors.Length == 0) monitors = ["Monitor 0"];

        _syncingControls = true;
        try
        {
            if (!_knownMonitors.SequenceEqual(monitors))
            {
                _knownMonitors = monitors;
                _monitorCombo.Items.Clear();
                _monitorCombo.Items.AddRange(monitors);
            }
            var targetIndex = Math.Clamp((int)activeMonitorIndex, 0, Math.Max(0, _monitorCombo.Items.Count - 1));
            if (_monitorCombo.SelectedIndex != targetIndex && !_monitorCombo.DroppedDown)
            {
                _monitorCombo.SelectedIndex = targetIndex;
            }
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private void SyncMappingControls(CoordinateMappingSettings settings)
    {
        if (_lastSyncedMapping == settings) return;
        _lastSyncedMapping = settings;

        _syncingControls = true;
        try
        {
            if (!_aspectModeCombo.DroppedDown)
                _aspectModeCombo.SelectedIndex = (int)settings.AspectMode;
            if (!_alignmentCombo.DroppedDown)
                _alignmentCombo.SelectedIndex = (int)settings.Alignment;
            _alignmentCombo.Enabled = settings.AspectMode != AspectRatioMode.Stretch;

            var presetIndex = ResolvePresetIndex(settings.MonitorRegion);
            if (!_regionPresetCombo.DroppedDown)
                _regionPresetCombo.SelectedIndex = presetIndex;

            if (!IsEditingCustomRegion())
            {
                _regionLeft.Value = Math.Clamp((decimal)(settings.MonitorRegion.LeftBps / 100.0), 0, 95);
                _regionTop.Value = Math.Clamp((decimal)(settings.MonitorRegion.TopBps / 100.0), 0, 95);
                _regionWidth.Value = Math.Clamp((decimal)(settings.MonitorRegion.WidthBps / 100.0), 5, 100);
                _regionHeight.Value = Math.Clamp((decimal)(settings.MonitorRegion.HeightBps / 100.0), 5, 100);
            }
            _customRegionRow.Enabled = presetIndex == 4;
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private bool IsEditingCustomRegion() =>
        _regionLeft.Focused || _regionTop.Focused || _regionWidth.Focused || _regionHeight.Focused;

    private static int ResolvePresetIndex(MonitorRegion region)
    {
        if (region == MonitorRegion.Full) return 0;
        if (region == MonitorRegion.LeftHalf) return 1;
        if (region == MonitorRegion.RightHalf) return 2;
        if (region == MonitorRegion.Center80) return 3;
        return 4;
    }

    private void OnMonitorChanged()
    {
        if (_syncingControls || _monitorCombo.SelectedIndex < 0) return;
        try
        {
            _uiFeedbackError = null;
            _host.SelectMonitorFromHost(checked((byte)_monitorCombo.SelectedIndex));
            RefreshStatus();
        }
        catch (Exception exception)
        {
            _uiFeedbackError = $"Não foi possível trocar de monitor: {exception.Message}";
            RefreshStatus();
        }
    }

    private void OnMappingControlsChanged()
    {
        if (_syncingControls) return;
        var aspectMode = (AspectRatioMode)Math.Clamp(_aspectModeCombo.SelectedIndex, 0, 2);
        var alignment = (AspectAlignment)Math.Clamp(_alignmentCombo.SelectedIndex, 0, 2);
        _alignmentCombo.Enabled = aspectMode != AspectRatioMode.Stretch;

        var current = _host.GetStatusSnapshot().MappingSettings;
        ApplyMapping(new CoordinateMappingSettings(aspectMode, alignment, current.MonitorRegion));
    }

    private void OnRegionPresetChanged()
    {
        if (_syncingControls) return;
        var index = _regionPresetCombo.SelectedIndex;
        _customRegionRow.Enabled = index == 4;
        if (index == 4) return;

        var region = index switch
        {
            1 => MonitorRegion.LeftHalf,
            2 => MonitorRegion.RightHalf,
            3 => MonitorRegion.Center80,
            _ => MonitorRegion.Full,
        };
        var current = _host.GetStatusSnapshot().MappingSettings;
        ApplyMapping(current with { MonitorRegion = region });
    }

    private void ApplyCustomRegion()
    {
        var left = (double)_regionLeft.Value;
        var top = (double)_regionTop.Value;
        var width = (double)_regionWidth.Value;
        var height = (double)_regionHeight.Value;
        if (left + width > 100.0 || top + height > 100.0)
        {
            _uiFeedbackError = "Região inválida: X + Largura e Y + Altura devem ser ≤ 100%.";
            RefreshStatus();
            return;
        }
        try
        {
            var region = MonitorRegion.FromPercentages(left, top, width, height);
            var current = _host.GetStatusSnapshot().MappingSettings;
            ApplyMapping(current with { MonitorRegion = region });
        }
        catch (Exception exception)
        {
            _uiFeedbackError = exception.Message;
            RefreshStatus();
        }
    }

    private void ApplyMapping(CoordinateMappingSettings settings)
    {
        try
        {
            _uiFeedbackError = null;
            _host.ClearLastError();
            _host.UpdateMappingSettings(settings);
            _lastSyncedMapping = null;
            RefreshStatus();
        }
        catch (Exception exception)
        {
            _uiFeedbackError = $"Erro ao aplicar mapeamento: {exception.Message}";
            RefreshStatus();
        }
    }

    private async void RetryAdbSetup()
    {
        _adbRetryButton.Enabled = false;
        _adbRetryButton.Text = "Verificando...";
        try
        {
            _uiFeedbackError = null;
            await _host.ConfigureAdbUsbAsync();
        }
        catch (Exception exception)
        {
            _uiFeedbackError = $"Erro ao configurar USB/ADB: {exception.Message}";
        }
        finally
        {
            if (!IsDisposed)
            {
                _adbRetryButton.Text = "Preparar USB";
                _adbRetryButton.Enabled = true;
                RefreshStatus();
            }
        }
    }

    private void ToggleLan()
    {
        try
        {
            _uiFeedbackError = null;
            _host.ClearLastError();
            if (_host.GetStatusSnapshot().LanEnabled)
            {
                _host.DisableLan();
            }
            else
            {
                _host.EnableLan();
            }
            RefreshStatus();
        }
        catch (Exception exception)
        {
            _uiFeedbackError = $"Erro ao alternar LAN: {exception.Message}";
            RefreshStatus();
        }
    }

    private void StartLanPairing()
    {
        try
        {
            _uiFeedbackError = null;
            _host.ClearLastError();
            _host.StartLanPairingWindow();
            RefreshStatus();
        }
        catch (Exception exception)
        {
            _uiFeedbackError = $"Erro ao gerar PIN LAN: {exception.Message}";
            RefreshStatus();
        }
    }

    private void RevokeTrustedDevices()
    {
        try
        {
            _uiFeedbackError = null;
            _host.RevokeAllTrustedLanClients();
            RefreshStatus();
        }
        catch (Exception exception)
        {
            _uiFeedbackError = $"Erro ao revogar dispositivos LAN: {exception.Message}";
            RefreshStatus();
        }
    }

    private void CopyLanCode()
    {
        if (!_host.TryGetActiveLanPairingPin(out var pin, out _)) return;
        TryCopyText(pin, _copyCodeButton, "Copiar PIN");
    }

    private void CopyDiagnostics()
    {
        var snapshot = _host.GetStatusSnapshot();
        var mapping = snapshot.MappingSettings;
        var text =
            $"DeskInk 1.0 | connected={snapshot.Connected} transport={snapshot.Transport} " +
            $"session={snapshot.SessionId?.ToString("X16") ?? "none"} monitor={snapshot.MonitorIndex}/{snapshot.MonitorCount} " +
            $"output={snapshot.OutputMode} aspect={mapping.AspectMode}/{mapping.Alignment} " +
            $"region={mapping.MonitorRegion.LeftBps},{mapping.MonitorRegion.TopBps}," +
            $"{mapping.MonitorRegion.WidthBps},{mapping.MonitorRegion.HeightBps} " +
            $"effective={snapshot.EffectiveDestination.Width}x{snapshot.EffectiveDestination.Height} " +
            $"frames={snapshot.Frames} samples={snapshot.Samples} " +
            $"adb=\"{snapshot.AdbStatus}\" lan={(snapshot.LanEnabled ? "on" : "off")} " +
            $"lanId={snapshot.LanIdentityCode ?? "off"} trustedLan={snapshot.TrustedLanClientCount} " +
            $"error=\"{snapshot.LastError ?? snapshot.LanError ?? "none"}\"";
        TryCopyText(text, _copyDiagnosticsButton, "Copiar diagnóstico");
    }

    private void TryCopyText(string text, Button button, string defaultLabel)
    {
        try
        {
            Clipboard.SetText(text);
            _uiFeedbackError = null;
            button.Text = "Copiado!";
            var reset = new System.Windows.Forms.Timer { Interval = 1500 };
            reset.Tick += (_, _) =>
            {
                reset.Stop();
                reset.Dispose();
                if (!IsDisposed) button.Text = defaultLabel;
            };
            reset.Start();
        }
        catch (Exception exception)
        {
            _uiFeedbackError = $"Não foi possível acessar a área de transferência: {exception.Message}";
            RefreshStatus();
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs eventArgs)
    {
        if (_exitRequested || eventArgs.CloseReason == CloseReason.WindowsShutDown) return;
        eventArgs.Cancel = true;
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        ShowInTaskbar = false;
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }
}
