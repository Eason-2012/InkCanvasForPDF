using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Text.Json;
using System.Text.Json.Nodes;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;
using iNKORE.UI.WPF.Modern.Controls;
using FIcon = FluentIcons.Common.Icon;

namespace InkCanvasForPDF.Controls;

/// <summary>设置覆盖层：NavigationView 侧栏（书写/外观）导航 + 右侧 SettingsCard 设置区。
/// 设置修改即时写回 InkToolViewModel 并保存到 Data\Settings.json。</summary>
public partial class SettingsView : System.Windows.Controls.UserControl
{
    /// <summary>浮动栏文字注释切换时触发（由 MainWindow 转发给 InkToolBar）。</summary>
    public event Action<bool>? FloatBarTextChanged;

    /// <summary>「显示画笔光标」切换时触发（由 MainWindow 同步黑板 PenCursorEnabled，PDF 侧走绑定即时生效）。</summary>
    public event Action<bool>? PenCursorChanged;

    /// <summary>「墨迹平滑」切换时触发（由 MainWindow 同步黑板 DefaultDrawingAttributes.FitToCurve，PDF 侧走 InkTool.FitToCurve）。</summary>
    public event Action<bool>? InkSmoothChanged;

    /// <summary>「时间笔锋墨迹点长满时间」修改时触发（由 MainWindow 同步所有页面时间笔锋控制器）。</summary>
    public event Action<int>? TimePenGrowMsChanged;

    /// <summary>「荧光笔启用压力感应」切换时触发（由 MainWindow 同步 PDF 页面控制器与画板）。</summary>
    public event Action<bool>? HighlighterPressureChanged;

    /// <summary>「墨迹过短关闭笔锋」修改时触发（由 MainWindow 同步 PDF 页面控制器与画板）。</summary>
    public event Action<double>? ShortInkLengthChanged;

    /// <summary>「启用中国传统毛笔墨迹样式」切换时触发（由 MainWindow 同步画板笔尖，PDF 侧走 InkTool 即时生效）。</summary>
    public event Action<bool>? BrushInkStyleChanged;

    /// <summary>「荧光笔启用荧光笔墨迹样式」切换时触发（由 MainWindow 同步画板笔尖，PDF 侧走 InkTool 即时生效）。</summary>
    public event Action<bool>? HighlighterInkStyleChanged;

    /// <summary>「选择笔锋样式」变更时触发（由 MainWindow 同步画板侧 InkStyle 并落盘）。</summary>
    public event Action<int>? PenStyleChanged;

    /// <summary>"选择笔锋样式"下拉框索引 → InkStyle 内部值（时间笔锋显示在第一位，但内部值仍为 3，兼容已保存的设置）。</summary>
    private static readonly int[] PenStyleMap = { 3, 0, 1, 2 };

    /// <summary>默认选项回填期间的重入守卫（程序化赋 SelectedIndex/Value 时不写回设置）。</summary>
    private bool _syncingDefaultOptions;

    /// <summary>当前打开的主题色取色弹层。</summary>
    private ColorPickerPopup? _accentPickerPopup;

    /// <summary>取色窗口最近一次关闭时间（规避按钮点击先失焦关闭、再触发 Click 的竞态）。</summary>
    private DateTime _accentPickerClosedAt;

    /// <summary>PDF 墨迹栏 / 黑板墨迹栏布局设置（缩放/边距/背景色）变更时触发（由 MainWindow 应用并转发 BoardView）。</summary>
    public event Action? BarLayoutChanged;

    /// <summary>「墨迹识别灵敏度」滑块变更时触发（值 = 相似度门槛百分比，由 MainWindow 推送到 PDF/画板两侧识别引擎）。</summary>
    public event Action<int>? InkToShapeSensitivityChanged;

    /// <summary>停顿强制识别 4 项设置任一变更时触发（由 MainWindow 统一重推画板；PDF 侧经活值 lambda 自动生效）。</summary>
    public event Action? PauseInkToShapeChanged;

    public SettingsView()
    {
        InitializeComponent();
        // 「查看更新日志」卡片描述：显示当前版本号（运行时取，不写死 XAML）
        ViewChangelogCard.Description = $"当前版本：v{UpdateService.CurrentVersion}";
        // 更新状态机/进度变化 → 重渲染状态区（本控件与应用同生命周期，构造期订阅一次即可；
        // ApplyUpdateState 带可选参不能直接方法组转换，用 lambda）
        UpdateService.StateChanged += () => ApplyUpdateState();
        UpdateService.ProgressChanged += () => ApplyUpdateState();
        Loaded += (_, _) =>
        {
            // 默认选中"基本选项"导航项；若实际未触发选中，也强制落到基本选项页。
            SelectDefaultItem();
            if (DataContext is MainViewModel vm)
            {
                // 把已保存的画笔光标设置应用到墨迹工具。
                vm.InkTool.ShowPenCursor = vm.Settings.IsShowCursor;
                // 已保存的墨迹平滑开关应用到墨迹工具。
                vm.InkTool.FitToCurve = vm.Settings.IsFitToCurve;
                // 已保存的时间笔锋长满时间回填输入框（TextChanged 幂等回写同值）。
                TimePenGrowMsBox.Text = vm.Settings.TimePenGrowMs.ToString();
                // 已保存的墨迹过短阈值回填输入框（TextChanged 幂等回写同值）。
                ShortInkLengthBox.Text = vm.Settings.ShortInkLengthPx.ToString();
                // 已保存的笔锋样式回填下拉框，并按样式决定"时间笔锋长满时间"卡片可见性。
                ComboBoxPenStyle.SelectedIndex = Math.Max(0, Array.IndexOf(PenStyleMap, Math.Clamp(vm.Settings.InkStyle, 0, 3)));
                UpdateTimePenCardVisibility();
                // 已保存的橡皮粗细 → 实际直径（15 + 3.5x），保证橡皮光标与设置一致。
                vm.InkTool.EraserSize = InkToolViewModel.EraserSizeFromSlider(vm.Settings.EraserSizeSetting);
                // 外观页初始即按保存值同步浮动栏文字。
                FloatBarTextChanged?.Invoke(vm.Settings.IsEnableDisPlayFloatBarText);
                // 启动恢复：主题选择与画板墨迹栏三项输入框（显示值用 0.## 去掉多余小数）。
                ComboBoxTheme.SelectedIndex = Math.Clamp(vm.Settings.Theme, 0, 2);
                BlackboardScaleBox.Text = FormatBarNumber(vm.Settings.BlackboardBarScale * 100);
                BlackboardBottomMarginBox.Text = FormatBarNumber(vm.Settings.BlackboardBarBottomMargin);
                BlackboardOpacityBox.Text = FormatBarNumber(vm.Settings.BlackboardBarOpacity * 100);
                // PDF 墨迹栏：预设位置 + 布局输入框回填（单位在框外，显示值用 0.## 去掉多余小数）。
                ComboBoxFloatingBarPosition.SelectedIndex = Math.Clamp(vm.Settings.FloatingBarPosition, 0, 5);
                UpdateFloatingBarPositionUi();
                FloatingBarScaleBox.Text = FormatBarNumber(vm.Settings.FloatingBarScale * 100);
                FloatingBarVerticalMarginBox.Text = FormatBarNumber(vm.Settings.FloatingBarBottomMargin);
                FloatingBarSideMarginBox.Text = FormatBarNumber(vm.Settings.FloatingBarRightMargin);
                FloatingBarOpacityBox.Text = FormatBarNumber(vm.Settings.FloatingBarOpacity * 100);
                // 主题色：应用保存的强调色。
                ThemeService.ApplyAccent(vm.Settings.AccentColor);
                // 墨迹识别：相似度门槛滑块回填（百分比即门槛；开关走绑定自动同步）。
                InkToShapeSensitivitySlider.Value = vm.Settings.InkToShapeSensitivity;
                InkToShapeSensitivityValue.Text = $"{vm.Settings.InkToShapeSensitivity}%";   // 显式同步提示文字，不依赖 ValueChanged 触发
                // 停顿强制识别：滑块与两个输入框回填（开关走绑定自动同步；TextChanged 幂等回写同值）。
                PauseInkToShapeSensitivitySlider.Value = vm.Settings.PauseInkToShapeSensitivity;
                PauseInkToShapeSensitivityValue.Text = $"{vm.Settings.PauseInkToShapeSensitivity}%";   // 显式同步提示文字，不依赖 ValueChanged 触发
                PauseInkToShapeDelayMsBox.Text = vm.Settings.PauseInkToShapeDelayMs.ToString();
                PauseInkToShapeToleranceBox.Text = vm.Settings.PauseInkToShapeTolerancePx.ToString();
                // 手掌擦除：阈值输入框回填 + 笔尖模式开关可用性同步（开关走绑定自动同步）。
                PalmModeThresholdBox.Text = vm.Settings.FingerModeBoundsWidth.ToString();
                NibModeThresholdBox.Text = vm.Settings.NibModeBoundsWidth.ToString();
                NibModeToggle.IsEnabled = vm.Settings.IsPalmEraseEnabled;
                // 数据存储：保留天数输入框回填（两个开关走绑定自动同步）。
                AutoCleanDaysBox.Text = vm.Settings.AutoCleanInkDays.ToString();
                // 应用更新：通道/代理回填（自动检查开关走绑定自动同步）+ 状态区首次渲染。
                UpdateChannelCombo.SelectedIndex = Math.Clamp(vm.Settings.UpdateChannel, 0, 1);
                UpdateProxyBox.Text = vm.Settings.UpdateProxy;
                // 保留双曲线渐近线：0=是/1=否/2=每次询问回填下拉框。
                ComboBoxHyperbolaAsymptoteOption.SelectedIndex = Math.Clamp(vm.Settings.HyperbolaAsymptoteOption, 0, 2);
                // 清空墨迹自动切换模式：PDF/画板默认 2（墨迹），越界值按界回填。
                ComboBoxPdfClearInkSwitchMode.SelectedIndex = Math.Clamp(vm.Settings.ClearInkAutoSwitchMode, 0, 3);
                ComboBoxBoardClearInkSwitchMode.SelectedIndex = Math.Clamp(vm.Settings.BoardClearInkAutoSwitchMode, 0, 3);
                // 默认选项（PDF 阅读 / 画板书写）：笔模式/粗细/不透明度/颜色/橡皮/开头项回填
                RefreshDefaultPdfControls();
                RefreshDefaultBoardControls();
                UpdateDefaultEraserSizeVisibility();
                ApplyUpdateState();
            }
        };
    }

    /// <summary>点击主题色按钮 → 打开/关闭无边框取色窗口。</summary>
    private void AccentColorButton_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null)
            return;
        if (_accentPickerPopup is { IsVisible: true })
        {
            _accentPickerPopup.Close();
            return;
        }
        // 窗口被本次点击的失焦关闭后 Click 还会触发一次：300ms 内不重开
        if ((DateTime.UtcNow - _accentPickerClosedAt).TotalMilliseconds < 300)
            return;
        ShowAccentPicker();
    }

    /// <summary>创建取色窗口：回填当前色/最近颜色，关闭时记录最近色并保存。</summary>
    private void ShowAccentPicker()
    {
        if (Vm is not { } vm)
            return;
        var picker = new ColorPickerPanel();
        picker.ColorChanged += OnAccentColorChanged;
        picker.SetColor((Color)ColorConverter.ConvertFromString(vm.Settings.AccentColor));
        picker.SetRecentColors(vm.Settings.RecentAccentColors);

        var popup = new ColorPickerPopup(picker);
        popup.Closed += (_, _) =>
        {
            RecordRecentAccentAndSave();
            _accentPickerClosedAt = DateTime.UtcNow;
            _accentPickerPopup = null;
        };
        _accentPickerPopup = popup;
        popup.ShowNear(AccentColorButton);
    }

    /// <summary>关闭时记录当前色：去重置顶，最多保留 8 个，并写入 Data\Settings.json。</summary>
    private void RecordRecentAccentAndSave()
    {
        if (Vm is not { } vm)
            return;
        var hex = vm.Settings.AccentColor.ToUpperInvariant();
        var recent = vm.Settings.RecentAccentColors ??= new();
        recent.RemoveAll(c => string.Equals(c, hex, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, hex);
        if (recent.Count > 8)
            recent.RemoveRange(8, recent.Count - 8);
        SettingsService.Save(vm.Settings);
    }

    /// <summary>拖动取色：即时预览强调色（不落盘）。</summary>
    private void OnAccentColorChanged(Color c)
    {
        if (Vm is not { } vm)
            return;
        var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        vm.Settings.AccentColor = hex;
        ThemeService.ApplyAccent(hex);
    }

    /// <summary>"设置为默认PDF应用"：写注册表设 .pdf 默认 + 刷新 Shell，成功走成功样式浮动通知；
    /// 失败走错误态浮动通知（固定文案，异常详情在 Data\error.log）并呼出系统「打开方式」对话框，
    /// 由用户选本应用一次、系统写入合法 UserChoice（均 3 秒自动消失，不打断操作）。</summary>
    private void SetDefaultPdfApp_Click(object sender, RoutedEventArgs e)
    {
        if (FileAssociationService.TrySetAsDefaultPdf(out _))
            ShowFloatingTipFromOwner("已成功设置为默认PDF打开应用",
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Success);
        else
        {
            ShowFloatingTipFromOwner("设置默认应用失败，请手动设置",
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
            // owner=主窗口句柄：对话框必在本窗口之上，阻塞至关闭（SHOpenWithDialog 失败时服务内部回退 rundll32）
            var owner = Window.GetWindow(this);
            FileAssociationService.OpenChooseAppDialog(
                owner is null ? IntPtr.Zero : new System.Windows.Interop.WindowInteropHelper(owner).Handle);
        }
    }

    /// <summary>取宿主 MainWindow 发浮动通知（同 InkToolBar 范式；拿不到宿主时不弹，静默记日志）。</summary>
    private void ShowFloatingTipFromOwner(string message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity severity)
    {
        if (Window.GetWindow(this) is MainWindow mw)
            mw.ShowFloatingTip(message, severity);
        else
            App.LogText("FloatingTip 不可用（无 MainWindow 宿主）：" + message);
    }

    /// <summary>默认选中"基本选项"导航项（首个 MenuItem），并把右侧内容切到基本选项页。</summary>
    private void SelectDefaultItem()
    {
        if (SettingsNav.SelectedItem == null && SettingsNav.MenuItems.Count > 0)
            SettingsNav.SelectedItem = SettingsNav.MenuItems[0];
        ShowSection("writing");
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>点 NavigationView 内置返回箭头：退出设置回到上一页（PDF/主页）。</summary>
    private void SettingsNav_BackRequested(NavigationView sender,
        iNKORE.UI.WPF.Modern.Controls.NavigationViewBackRequestedEventArgs args)
    {
        if (Vm is { } vm)
            vm.IsSettingsVisible = false;
    }

    private void SettingsNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        _accentPickerPopup?.Close();
        if (sender.SelectedItem is not NavigationViewItem item)
            return;
        ShowSection(item.Tag as string ?? "writing");
    }

    /// <summary>依导航选择切换右侧设置区（writing=基本选项，appearance=应用主题，pdfbar=PDF阅读，boardbar=画板书写，inkstyle=墨迹样式，inkrecog=墨迹识别，about=关于应用）。</summary>
    private void ShowSection(string tag)
    {
        WritingSection.Visibility = tag == "writing" ? Visibility.Visible : Visibility.Collapsed;
        AppearanceSection.Visibility = tag == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        PdfBarSection.Visibility = tag == "pdfbar" ? Visibility.Visible : Visibility.Collapsed;
        BoardBarSection.Visibility = tag == "boardbar" ? Visibility.Visible : Visibility.Collapsed;
        InkStyleSection.Visibility = tag == "inkstyle" ? Visibility.Visible : Visibility.Collapsed;
        InkRecognitionSection.Visibility = tag == "inkrecog" ? Visibility.Visible : Visibility.Collapsed;
        PalmEraseSection.Visibility = tag == "palmerase" ? Visibility.Visible : Visibility.Collapsed;
        DataStorageSection.Visibility = tag == "datastorage" ? Visibility.Visible : Visibility.Collapsed;
        UpdateSection.Visibility = tag == "update" ? Visibility.Visible : Visibility.Collapsed;
        AboutSection.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "update")
            ApplyUpdateState();   // 进入更新页时按最新状态渲染（启动初始化可能晚于本控件 Loaded）
    }

    /// <summary>关于页超链接：用系统默认浏览器打开 Tag 中的 URL。</summary>
    private void AboutHyperlink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Hyperlink { Tag: string url })
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    /// <summary>第三方代码参考：读取输出目录 Resources 下的 dependencies.g.json，
    /// 以「库名 + 链接」列表在 iuwm ContentDialog 中展示（格式对齐旧项目 AboutView）。</summary>
    private async void ThirdPartyDeps_Click(object sender, RoutedEventArgs e)
    {
        var root = new iNKORE.UI.WPF.Controls.SimpleStackPanel { Spacing = 8, Margin = new Thickness(8) };
        var items = LoadDependencyInfos();
        if (items.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "未找到第三方依赖清单。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "ToolbarForegroundBrush");
            root.Children.Add(empty);
        }
        else
        {
            foreach (var (name, url) in items)
            {
                var item = new StackPanel { Orientation = Orientation.Vertical };
                var nameBlock = new TextBlock
                {
                    Text = name,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 2),
                };
                nameBlock.SetResourceReference(TextBlock.ForegroundProperty, "ToolbarForegroundBrush");
                item.Children.Add(nameBlock);

                if (!string.IsNullOrWhiteSpace(url))
                    item.Children.Add(BuildDependencyLink(url));
                root.Children.Add(item);
            }
        }

        var dialog = new ContentDialog
        {
            Title = "第三方代码参考",
            Content = new ScrollViewer
            {
                Content = root,
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
            CloseButtonText = "关闭",
            Owner = Window.GetWindow(this) ?? Application.Current.MainWindow,
        };
        dialog.SetResourceReference(ContentDialog.CloseButtonStyleProperty,
            iNKORE.UI.WPF.Modern.ThemeKeys.AccentButtonStyleKey);
        await dialog.ShowAsync();
    }

    /// <summary>依赖条目链接行：12px 强调色链接文本，点击复用 AboutHyperlink_Click 打开 Tag 中的 URL。</summary>
    private TextBlock BuildDependencyLink(string url)
    {
        var linkBlock = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        linkBlock.SetResourceReference(TextBlock.ForegroundProperty,
            iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey);
        var link = new Hyperlink(new Run(url)) { Tag = url };
        link.Click += AboutHyperlink_Click;
        linkBlock.Inlines.Add(link);
        return linkBlock;
    }

    /// <summary>读取输出目录 Resources 下的第三方依赖清单，按显示名排序；缺文件/解析失败记日志并返回空表。</summary>
    private static List<(string Name, string Url)> LoadDependencyInfos()
    {
        // 取首个存在的字符串字段（JSON null 视同缺失继续找下一个）
        static string? Pick(JsonObject o, params string[] keys)
        {
            foreach (var k in keys)
                if (o[k] is JsonValue v && v.TryGetValue(out string? s))
                    return s;
            return null;
        }

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Resources", "dependencies.g.json");
            if (!File.Exists(path))
                return new List<(string Name, string Url)>();
            using var reader = new StreamReader(path);
            // 容忍尾随逗号，防止清单被工具再次生成出尾随逗号时解析失败
            var opts = new JsonDocumentOptions { AllowTrailingCommas = true };
            if (JsonNode.Parse(reader.ReadToEnd(), documentOptions: opts) is not JsonArray arr)
                return new List<(string Name, string Url)>();

            var list = new List<(string Name, string Url)>();
            foreach (var token in arr.OfType<JsonObject>())
            {
                var name = Pick(token, "RepositoryId", "PackageId");
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var url = Pick(token, "RepositoryProjectUrl", "PackageProjectUrl", "LicenseUrl") ?? "";
                list.Add((name, url));
            }
            return list.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            App.Log("About.LoadDependencies", ex);
            return new List<(string Name, string Url)>();
        }
    }

    /// <summary>开放源代码许可：读取编译进程序集的 LICENSE，在 iuwm ContentDialog 中滚动展示全文。</summary>
    private async void OpenSourceLicense_Click(object sender, RoutedEventArgs e)
    {
        var text = LoadLicenseText();
        var body = new TextBlock
        {
            Text = string.IsNullOrEmpty(text) ? "未找到许可证文本。" : text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "ToolbarForegroundBrush");

        var dialog = new ContentDialog
        {
            Title = "开放源代码许可",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 420,
                MaxWidth = 450,   // 收窄文字列：弹窗自适应到 ≈498px，避免被全文最长行撑宽产生右侧留白
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            CloseButtonText = "关闭",
            Owner = Window.GetWindow(this) ?? Application.Current.MainWindow,
        };
        dialog.SetResourceReference(ContentDialog.CloseButtonStyleProperty,
            iNKORE.UI.WPF.Modern.ThemeKeys.AccentButtonStyleKey);
        await dialog.ShowAsync();
    }

    /// <summary>读取编译进程序集的 LICENSE 文本；缺资源/读取失败记日志并返回空串。</summary>
    private static string LoadLicenseText()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/LICENSE");
            using var stream = Application.GetResourceStream(uri)!.Stream;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            App.Log("About.LoadLicense", ex);
            return string.Empty;
        }
    }

    private void ShowCursorToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.InkTool.ShowPenCursor = vm.Settings.IsShowCursor;
        PenCursorChanged?.Invoke(vm.Settings.IsShowCursor);   // 同步黑板即时生效
        SettingsService.Save(vm.Settings);
    }

    private void InkSmoothToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.InkTool.FitToCurve = vm.Settings.IsFitToCurve;
        InkSmoothChanged?.Invoke(vm.Settings.IsFitToCurve);   // 同步黑板即时生效
        SettingsService.Save(vm.Settings);
    }

    private void HighlighterPressureToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        HighlighterPressureChanged?.Invoke(vm.Settings.HighlighterPressureEnabled);   // 同步 PDF 与画板即时生效
        SettingsService.Save(vm.Settings);
    }

    /// <summary>墨迹过短关闭笔锋：留空或 0 = 关闭；其余解析后仅保证 ≥0（有效范围），无上限，写回设置、存盘并通知 MainWindow 同步控制器。</summary>
    private void ShortInkLengthBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        string text = ShortInkLengthBox.Text.Trim();
        double px;
        if (text.Length == 0)
        {
            px = 0;   // 留空 = 关闭补长
        }
        else if (!double.TryParse(text, out px))
        {
            return;   // 中途输入（负号/字母等）不处理，保留上次有效值
        }
        px = Math.Max(0, px);   // 仅有效下限，不限制大小上限
        if (Math.Abs(vm.Settings.ShortInkLengthPx - px) < 1e-9)
            return;   // 回填或同值：不重复存盘
        vm.Settings.ShortInkLengthPx = px;
        SettingsService.Save(vm.Settings);
        ShortInkLengthChanged?.Invoke(px);
    }

    private void BrushInkStyleToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.InkTool.BrushInkStyleEnabled = vm.Settings.BrushInkStyleEnabled;   // PDF 侧即时生效（重建 DA → 刷新笔尖光标）
        BrushInkStyleChanged?.Invoke(vm.Settings.BrushInkStyleEnabled);       // 同步画板
        SettingsService.Save(vm.Settings);
    }

    private void HighlighterInkStyleToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.InkTool.HighlighterInkStyleEnabled = vm.Settings.HighlighterInkStyleEnabled;   // PDF 侧即时生效（重建 DA → 刷新笔尖光标）
        HighlighterInkStyleChanged?.Invoke(vm.Settings.HighlighterInkStyleEnabled);       // 同步画板
        SettingsService.Save(vm.Settings);
    }

    /// <summary>笔锋样式选择：写回设置与 InkTool（PDF 侧即时生效）、更新时间笔锋卡片可见性、存盘并通知 MainWindow 同步画板。</summary>
    private void ComboBoxPenStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm || ComboBoxPenStyle.SelectedIndex < 0)
            return;
        int style = PenStyleMap[ComboBoxPenStyle.SelectedIndex];
        vm.Settings.InkStyle = style;
        vm.InkTool.InkStyle = style;   // PDF 侧即时生效（PropertyChanged → MainWindow.RefreshTimePressureArmed）
        UpdateTimePenCardVisibility();
        SettingsService.Save(vm.Settings);
        PenStyleChanged?.Invoke(style);
    }

    /// <summary>保留双曲线渐近线：0=是/1=否/2=每次询问（下标即设置值），写回设置并存盘（PDF 与画板读取时即时生效，无需推送）。</summary>
    private void ComboBoxHyperbolaAsymptoteOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm || ComboBoxHyperbolaAsymptoteOption.SelectedIndex < 0)
            return;
        vm.Settings.HyperbolaAsymptoteOption = ComboBoxHyperbolaAsymptoteOption.SelectedIndex;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>PDF 侧「清空墨迹自动切换模式」下拉框：写设置并落盘（0=保持在橡皮 1=鼠标 2=墨迹 3=选择）。</summary>
    private void ComboBoxPdfClearInkSwitchMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm || ComboBoxPdfClearInkSwitchMode.SelectedIndex < 0)
            return;
        if (vm.Settings.ClearInkAutoSwitchMode == ComboBoxPdfClearInkSwitchMode.SelectedIndex)
            return;   // 回填同值：不重复存盘
        vm.Settings.ClearInkAutoSwitchMode = ComboBoxPdfClearInkSwitchMode.SelectedIndex;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>画板侧「清空墨迹自动切换模式」下拉框（与 PDF 侧独立，不互通）。</summary>
    private void ComboBoxBoardClearInkSwitchMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm || ComboBoxBoardClearInkSwitchMode.SelectedIndex < 0)
            return;
        if (vm.Settings.BoardClearInkAutoSwitchMode == ComboBoxBoardClearInkSwitchMode.SelectedIndex)
            return;   // 回填同值：不重复存盘
        vm.Settings.BoardClearInkAutoSwitchMode = ComboBoxBoardClearInkSwitchMode.SelectedIndex;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>时间笔锋专属卡片（长满时间、墨迹过短关闭笔锋）仅当笔锋样式 = 时间笔锋（3）时显示。</summary>
    private void UpdateTimePenCardVisibility()
    {
        var visibility = (Vm?.Settings.InkStyle == 3) ? Visibility.Visible : Visibility.Collapsed;
        TimePenGrowMsCard.Visibility = visibility;
        ShortInkLengthCard.Visibility = visibility;
    }

    /// <summary>时间笔锋长满时间输入：解析后仅保证 ≥1ms（有效范围），无上限，写回设置、存盘并通知 MainWindow 同步控制器。</summary>
    private void TimePenGrowMsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (!int.TryParse(TimePenGrowMsBox.Text.Trim(), out int ms))
            return;   // 中途输入（空串/负号等）不处理，保留上次有效值
        ms = Math.Max(1, ms);   // 仅有效下限，不限制大小上限
        if (vm.Settings.TimePenGrowMs == ms)
            return;   // 回填或同值：不重复存盘
        vm.Settings.TimePenGrowMs = ms;
        SettingsService.Save(vm.Settings);
        TimePenGrowMsChanged?.Invoke(ms);
    }

    private void FloatBarTextToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        FloatBarTextChanged?.Invoke(vm.Settings.IsEnableDisPlayFloatBarText);
        SettingsService.Save(vm.Settings);
    }

    // ────────── 颜色主题（抄 ICA ComboBoxTheme_SelectionChanged：记偏好 → 应用 → 存盘）──────────

    private void ComboBoxTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.Settings.Theme = ComboBoxTheme.SelectedIndex;
        ThemeService.Apply(vm.Settings.Theme);
        SettingsService.Save(vm.Settings);
    }

    // ────────── PDF 墨迹栏 / 黑板墨迹栏布局（缩放/边距/背景色；任何变更 → 存盘 + 通知 MainWindow 应用）──────────

    private void ComboBoxFloatingBarPosition_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.Settings.FloatingBarPosition = Math.Clamp(ComboBoxFloatingBarPosition.SelectedIndex, 0, 5);
        UpdateFloatingBarPositionUi();
        BarLayoutChanged?.Invoke();
        SettingsService.Save(vm.Settings);
    }

    /// <summary>预设位置联动：顶部预设把纵向边距改名「顶部边距」并换 PaddingTop；中间预设隐藏左/右侧边距行。</summary>
    private void UpdateFloatingBarPositionUi()
    {
        int pos = Math.Clamp(ComboBoxFloatingBarPosition.SelectedIndex, 0, 5);
        bool isTop = pos is 0 or 1 or 2;
        CardFloatingBarVerticalMargin.Header = isTop ? "顶部边距" : "底部边距";
        FloatingBarVerticalMarginIcon.Icon = isTop ? FIcon.PaddingTop : FIcon.PaddingDown;

        switch (pos)
        {
            case 0:
            case 3:
                CardFloatingBarSideMargin.Visibility = Visibility.Visible;
                CardFloatingBarSideMargin.Header = "左侧边距";
                FloatingBarSideMarginIcon.Icon = FIcon.PaddingLeft;
                break;
            case 2:
            case 5:
                CardFloatingBarSideMargin.Visibility = Visibility.Visible;
                CardFloatingBarSideMargin.Header = "右侧边距";
                FloatingBarSideMarginIcon.Icon = FIcon.PaddingRight;
                break;
            default:   // 1 中上侧 / 4 中下侧：水平居中，无需左右边距
                CardFloatingBarSideMargin.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void BarNumberBox_LostFocus(object sender, RoutedEventArgs e) => CommitBarNumberBox(sender as TextBox);

    private void BarNumberBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        CommitBarNumberBox(sender as TextBox);
        Keyboard.ClearFocus();   // 失焦再走一次提交（同值幂等），并让用户看到规范化后的文本
    }

    /// <summary>墨迹栏布局输入框提交：失焦/回车时校验并写回；无效输入恢复当前设置值。
    /// 缩放/边距不设大小上限（仅缩放 > 0、边距 ≥ 0），不透明度只允许 0~100%。</summary>
    private void CommitBarNumberBox(TextBox? box)
    {
        if (Vm is not { } vm || box is null)
            return;
        if (!double.TryParse(box.Text.Trim(), out double value))
        {
            box.Text = FormatBarNumber(GetBarBoxValue(vm, box.Name));
            return;
        }

        bool changed;
        switch (box.Name)
        {
            case nameof(FloatingBarScaleBox):
                if (value <= 0)
                {
                    box.Text = FormatBarNumber(vm.Settings.FloatingBarScale * 100);
                    return;
                }
                changed = Math.Abs(vm.Settings.FloatingBarScale - value / 100.0) > 1e-9;
                vm.Settings.FloatingBarScale = value / 100.0;
                break;
            case nameof(FloatingBarVerticalMarginBox):
                if (value < 0)
                {
                    box.Text = FormatBarNumber(vm.Settings.FloatingBarBottomMargin);
                    return;
                }
                changed = Math.Abs(vm.Settings.FloatingBarBottomMargin - value) > 1e-9;
                vm.Settings.FloatingBarBottomMargin = value;
                break;
            case nameof(FloatingBarSideMarginBox):
                if (value < 0)
                {
                    box.Text = FormatBarNumber(vm.Settings.FloatingBarRightMargin);
                    return;
                }
                changed = Math.Abs(vm.Settings.FloatingBarRightMargin - value) > 1e-9;
                vm.Settings.FloatingBarRightMargin = value;
                break;
            case nameof(FloatingBarOpacityBox):
                value = Math.Clamp(value, 0, 100);
                changed = Math.Abs(vm.Settings.FloatingBarOpacity - value / 100.0) > 1e-9;
                vm.Settings.FloatingBarOpacity = value / 100.0;
                break;
            case nameof(BlackboardScaleBox):
                if (value <= 0)
                {
                    box.Text = FormatBarNumber(vm.Settings.BlackboardBarScale * 100);
                    return;
                }
                changed = Math.Abs(vm.Settings.BlackboardBarScale - value / 100.0) > 1e-9;
                vm.Settings.BlackboardBarScale = value / 100.0;
                break;
            case nameof(BlackboardBottomMarginBox):
                if (value < 0)
                {
                    box.Text = FormatBarNumber(vm.Settings.BlackboardBarBottomMargin);
                    return;
                }
                changed = Math.Abs(vm.Settings.BlackboardBarBottomMargin - value) > 1e-9;
                vm.Settings.BlackboardBarBottomMargin = value;
                break;
            case nameof(BlackboardOpacityBox):
                value = Math.Clamp(value, 0, 100);
                changed = Math.Abs(vm.Settings.BlackboardBarOpacity - value / 100.0) > 1e-9;
                vm.Settings.BlackboardBarOpacity = value / 100.0;
                break;
            default:
                return;
        }

        box.Text = FormatBarNumber(value);
        if (!changed)
            return;
        BarLayoutChanged?.Invoke();
        SettingsService.Save(vm.Settings);
    }

    private static double GetBarBoxValue(MainViewModel vm, string boxName) => boxName switch
    {
        nameof(FloatingBarScaleBox) => vm.Settings.FloatingBarScale * 100,
        nameof(FloatingBarVerticalMarginBox) => vm.Settings.FloatingBarBottomMargin,
        nameof(FloatingBarSideMarginBox) => vm.Settings.FloatingBarRightMargin,
        nameof(FloatingBarOpacityBox) => vm.Settings.FloatingBarOpacity * 100,
        nameof(BlackboardScaleBox) => vm.Settings.BlackboardBarScale * 100,
        nameof(BlackboardBottomMarginBox) => vm.Settings.BlackboardBarBottomMargin,
        nameof(BlackboardOpacityBox) => vm.Settings.BlackboardBarOpacity * 100,
        _ => 0,
    };

    private static string FormatBarNumber(double value) => value.ToString("0.##");

    private void ColorfulFloatingBarToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        BarLayoutChanged?.Invoke();
        SettingsService.Save(vm.Settings);
    }

    // ────────── 墨迹识别（开关走全局真源；灵敏度滑块百分比 = 相似度门槛）──────────

    private void InkToShapeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        // 写 VM 即经既有 PropertyChanged 链传播：PDF 引擎 + 画板墨迹面板镜像（MainWindow.ApplyInkToShapeEnabled）。
        vm.InkTool.IsInkToShapeEnabled = vm.Settings.IsInkToShapeEnabled;
        SettingsService.Save(vm.Settings);
    }

    private void InkToShapeSensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Vm is not { } vm)
            return;
        int value = (int)e.NewValue;
        vm.Settings.InkToShapeSensitivity = value;
        InkToShapeSensitivityValue.Text = $"{value}%";
        InkToShapeSensitivityChanged?.Invoke(value);
        SettingsService.Save(vm.Settings);
    }

    // ────────── 停顿强制识别（独立开关；灵敏度 = 相似度门槛；时间/容错 = 输入框）──────────

    private void PauseInkToShapeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        SettingsService.Save(vm.Settings);
        PauseInkToShapeChanged?.Invoke();
    }

    private void PauseInkToShapeSensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Vm is not { } vm)
            return;
        int value = (int)e.NewValue;
        vm.Settings.PauseInkToShapeSensitivity = value;
        PauseInkToShapeSensitivityValue.Text = $"{value}%";
        SettingsService.Save(vm.Settings);
        PauseInkToShapeChanged?.Invoke();
    }

    /// <summary>停顿触发时间输入：解析后仅保证 ≥1ms（有效范围），无上限，写回设置、存盘并通知重推画板。</summary>
    private void PauseInkToShapeDelayMsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (!int.TryParse(PauseInkToShapeDelayMsBox.Text.Trim(), out int ms))
            return;   // 中途输入（空串/负号等）不处理，保留上次有效值
        ms = Math.Max(1, ms);   // 仅有效下限，不限制大小上限
        if (vm.Settings.PauseInkToShapeDelayMs == ms)
            return;   // 回填或同值：不重复存盘
        vm.Settings.PauseInkToShapeDelayMs = ms;
        SettingsService.Save(vm.Settings);
        PauseInkToShapeChanged?.Invoke();
    }

    /// <summary>停顿容错值输入：解析后仅保证 ≥0px（有效范围），无上限，写回设置、存盘并通知重推画板。</summary>
    private void PauseInkToShapeToleranceBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (!int.TryParse(PauseInkToShapeToleranceBox.Text.Trim(), out int px))
            return;
        px = Math.Max(0, px);   // 仅有效下限，不限制大小上限
        if (vm.Settings.PauseInkToShapeTolerancePx == px)
            return;
        vm.Settings.PauseInkToShapeTolerancePx = px;
        SettingsService.Save(vm.Settings);
        PauseInkToShapeChanged?.Invoke();
    }

    // ────────── 手掌擦除（开关即时生效：消费方实时读 Settings；橡皮菜单打开时回读同步）──────────

    /// <summary>手掌擦除开关：只联动笔尖模式卡片可用性（不强制关笔尖模式本身）并存盘。</summary>
    private void PalmEraseToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        NibModeToggle.IsEnabled = vm.Settings.IsPalmEraseEnabled;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>笔尖模式开关：存盘即可（PDF/画板触摸判定实时读取）。</summary>
    private void NibModeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>手掌模式触摸阈值输入：解析后仅保证 ≥0px（有效范围），无上限，写回 FingerModeBoundsWidth 并存盘。</summary>
    private void PalmModeThresholdBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (!int.TryParse(PalmModeThresholdBox.Text.Trim(), out int px))
            return;   // 中途输入（空串/负号等）不处理，保留上次有效值
        px = Math.Max(0, px);   // 仅有效下限，不限制大小上限
        if (vm.Settings.FingerModeBoundsWidth == px)
            return;   // 回填或同值：不重复存盘
        vm.Settings.FingerModeBoundsWidth = px;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>笔尖模式触摸阈值输入：解析后仅保证 ≥0px（有效范围），无上限，写回 NibModeBoundsWidth 并存盘。</summary>
    private void NibModeThresholdBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (!int.TryParse(NibModeThresholdBox.Text.Trim(), out int px))
            return;
        px = Math.Max(0, px);   // 仅有效下限，不限制大小上限
        if (vm.Settings.NibModeBoundsWidth == px)
            return;
        vm.Settings.NibModeBoundsWidth = px;
        SettingsService.Save(vm.Settings);
    }

    // ══ 数据存储 ══

    /// <summary>自动保存墨迹书写数据：关闭=立即 flush 当前库并停用（完全停用：不读不写，E1）；
    /// 开启=存盘即可，下次打开 PDF 生效（当前已打开文档不现场建库）。</summary>
    private void AutoSaveInkToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        SettingsService.Save(vm.Settings);
        if (!vm.Settings.IsAutoSaveInk)
            vm.StopInkPersistence();   // DocumentClosing → MainWindow.FlushInkStore → InkStore=null
    }

    /// <summary>自动删除超期墨迹数据开关：仅落盘（删除仅发生在下次启动，与"启动时删除"语义一致）。</summary>
    private void AutoCleanInkToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>保留天数输入：解析后仅保证 ≥1 天（有效范围），无上限，写回并存盘（照 TimePenGrowMsBox 模板）。</summary>
    private void AutoCleanDaysBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (!int.TryParse(AutoCleanDaysBox.Text.Trim(), out int days))
            return;   // 中途输入（空串/负号等）不处理，保留上次有效值
        days = Math.Max(1, days);   // 仅有效下限，不限制大小上限
        if (vm.Settings.AutoCleanInkDays == days)
            return;   // 回填或同值：不重复存盘
        vm.Settings.AutoCleanInkDays = days;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>打开墨迹数据存储目录（运行目录 Data\Ink）：不存在先创建，再交资源管理器打开。</summary>
    private void OpenInkStorageDir_Click(object sender, RoutedEventArgs e)
        => OpenStorageDirectory(Path.Combine(AppContext.BaseDirectory, "Data", "Ink"));

    /// <summary>打开应用数据存储目录（运行目录 Data，含 Settings.json / error.log / Ink\ 等）。</summary>
    private void OpenAppDataDir_Click(object sender, RoutedEventArgs e)
        => OpenStorageDirectory(Path.Combine(AppContext.BaseDirectory, "Data"));

    /// <summary>创建（如缺失）并用资源管理器打开指定目录；失败写 error.log，不影响设置页状态。</summary>
    private static void OpenStorageDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Log("数据存储", ex);
        }
    }

    /// <summary>彩蛋：全校师生通透人生 → 系统音量拉满后跳转 B 站。</summary>
    private void EnjoyLife_Click(object sender, RoutedEventArgs e)
        => OpenEggWithFullVolume("https://www.bilibili.com/video/BV1ExpA6aE3U/");

    /// <summary>彩蛋：学校食堂宣传片 → 系统音量拉满后跳转 B 站。</summary>
    private void CanteenVideo_Click(object sender, RoutedEventArgs e)
        => OpenEggWithFullVolume("https://www.bilibili.com/video/BV1ho4y1878K/");

    /// <summary>彩蛋共用流程：系统主音量调 100%（成功才播报通知，失败静默记日志）→ 打开链接 → 播报跳转通知。</summary>
    private void OpenEggWithFullVolume(string url)
    {
        if (SystemVolumeService.SetMaxVolume())
            ShowFloatingTipFromOwner("已调节系统环境，获得最佳体验😜", InfoBarSeverity.Success);
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        ShowFloatingTipFromOwner("正在跳转哔哩哔哩", InfoBarSeverity.Success);
    }

    // ═══════════ 应用更新（状态区 + 检查/下载/安装流程 + 更新日志）═══════════

    /// <summary>按 UpdateService 状态机 + 设置渲染状态区（图标/标题/副标题/按钮/进度条；状态表见计划）。
    /// forceAutoUpdateOff：关闭自动更新开关时强制渲染「已关闭自动更新」，立即反馈、不依赖服务态。</summary>
    private void ApplyUpdateState(bool forceAutoUpdateOff = false)
    {
        if (Vm is not { } vm)
            return;
        var settings = vm.Settings;
        var state = forceAutoUpdateOff ? UpdateState.AutoUpdateOff : UpdateService.State;
        // 服务只产出 UpToDate；自动检查关闭且无其它进展 → 已关闭自动更新态
        if (state == UpdateState.UpToDate && !settings.IsAutoCheckUpdate)
            state = UpdateState.AutoUpdateOff;

        var checkTime = string.IsNullOrEmpty(settings.LastUpdateCheckTime)
            ? "上次检查时间： 尚未检查"
            : $"上次检查时间： {settings.LastUpdateCheckTime}";

        FIcon icon;
        string title, subtitle, button;
        bool buttonEnabled = true;
        bool barVisible = false, barIndeterminate = false, barError = false, barPaused = false;

        switch (state)
        {
            case UpdateState.Checking:
                icon = FIcon.ApprovalsApp;
                title = "正在检查最新版本";
                subtitle = checkTime;
                button = "检查更新";
                buttonEnabled = false;
                barVisible = true;
                barIndeterminate = true;
                break;
            case UpdateState.Downloading:
                icon = FIcon.ArrowDownload;
                title = "正在下载最新版本";
                subtitle = $"最新版本： v{UpdateService.PendingVersion}";
                button = "检查更新";
                buttonEnabled = false;
                barVisible = true;
                break;
            case UpdateState.Error:
                icon = FIcon.ErrorCircle;
                title = "更新发生错误";
                subtitle = string.IsNullOrEmpty(UpdateService.ErrorMessage) ? "未知错误" : UpdateService.ErrorMessage;
                button = "检查更新";
                barVisible = true;
                barIndeterminate = true;   // 画廊写法：IsIndeterminate + ShowError
                barError = true;
                break;
            case UpdateState.AutoUpdateOff:
                icon = FIcon.Pause;
                title = "已关闭自动更新";
                subtitle = "您可以点击右侧按钮手动更新";
                button = "检查更新";
                barVisible = true;
                barIndeterminate = true;   // 不确定进度条 + 暂停态（对齐 Error 态画廊写法）
                barPaused = true;
                break;
            case UpdateState.ReadyToInstall:
                icon = FIcon.ArrowClockwise;
                title = "已下载最新版本";
                subtitle = "点击右侧按钮立即更新";
                button = "立即更新";
                break;
            default:   // UpToDate
                icon = FIcon.ArrowSync;
                title = "您已更新到最新版本";
                subtitle = checkTime;
                button = "检查更新";
                break;
        }

        UpdateStateIcon.Icon = icon;
        UpdateStateTitle.Text = title;
        UpdateStateSubtitle.Text = subtitle;
        UpdateStateButton.Content = button;
        UpdateStateButton.IsEnabled = buttonEnabled;   // 强调样式固定在 XAML，各态仅变文字/灰置

        UpdateProgressBar.Visibility = barVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgressBar.IsIndeterminate = barIndeterminate;
        UpdateProgressBar.ShowError = barError;
        UpdateProgressBar.ShowPaused = barPaused;
        if (barVisible && !barIndeterminate)
            UpdateProgressBar.Value = Math.Clamp(UpdateService.DownloadProgress, 0, 100);
    }

    /// <summary>状态区按钮：ReadyToInstall 态 = 立即更新（/restart 可见安装 + 退出应用）；其余 = 手动检查并下载。</summary>
    private async void UpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;

        if (UpdateService.State == UpdateState.ReadyToInstall)
        {
            UpdateStateButton.IsEnabled = false;                // 关闭实例期间防重复点击
            UpdateStateButton.Content = "正在关闭实例…";
            try
            {
                UpdateService.ClaimInstall();                   // ① 接管：其他实例退出时不再自行启动安装器
                ConsoleLog.Write("应用更新", "立即更新: 已接管安装");
                await UpdateService.CloseOtherInstancesAsync(); // ② 优雅关闭全部其他实例并等待退出
                ConsoleLog.Write("应用更新", "立即更新: 实例已退出");
                UpdateService.StartInstall(UpdateService.GetSetupPath(), restart: true); // ③ 启动安装器
                Application.Current.Shutdown();                 // ④ 退出本实例
            }
            catch (Exception ex)
            {
                UpdateStateButton.IsEnabled = true;             // 失败回退：恢复按钮可再点
                UpdateStateButton.Content = "立即更新";
                App.Log("Update.StartInstall", ex);
                ShowFloatingTipFromOwner("更新失败：" + ex.Message, InfoBarSeverity.Error);
            }
            return;
        }

        await UpdateService.RunCheckAndDownloadAsync(vm.Settings, manual: true, ShowFloatingTipFromOwner);
    }

    /// <summary>启用自动检查更新：显式回写开关值（不依赖绑定先于事件的时序）+ 存盘；
    /// 关闭时强制立即渲染「已关闭自动更新」，开启时按服务态渲染。</summary>
    private void AutoUpdateToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.Settings.IsAutoCheckUpdate = AutoUpdateToggle.IsOn;
        SettingsService.Save(vm.Settings);
        ApplyUpdateState(forceAutoUpdateOff: !AutoUpdateToggle.IsOn);
    }

    /// <summary>更新通道切换：写回设置、使已下载待装包失效、存盘并重渲染（同值回填不处理）。</summary>
    private void UpdateChannelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm || UpdateChannelCombo.SelectedIndex < 0)
            return;
        if (vm.Settings.UpdateChannel == UpdateChannelCombo.SelectedIndex)
            return;   // 回填或同值：不重复存盘
        vm.Settings.UpdateChannel = UpdateChannelCombo.SelectedIndex;
        UpdateService.InvalidatePendingInstall(vm.Settings);
        SettingsService.Save(vm.Settings);
        ApplyUpdateState();
    }

    /// <summary>更新代理修改：写回设置（前缀拼接在服务侧）、使待装包失效、存盘（同值回填不处理）。</summary>
    private void UpdateProxyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        var proxy = UpdateProxyBox.Text.Trim();
        if (vm.Settings.UpdateProxy == proxy)
            return;
        vm.Settings.UpdateProxy = proxy;
        UpdateService.InvalidatePendingInstall(vm.Settings);
        SettingsService.Save(vm.Settings);
        ApplyUpdateState();
    }

    /// <summary>查看更新日志：取当前版本 Release 正文（Markdown），iuwm ContentDialog 用 Sage.MarkdownRenderer 渲染展示；
    /// WebView2 不可用时回退纯文本。</summary>
    private async void ViewChangelog_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;

        var loading = new TextBlock { Text = "正在获取更新日志…", Margin = new Thickness(8) };
        var dialog = new ContentDialog
        {
            Title = "更新日志",
            Content = loading,
            CloseButtonText = "关闭",
            Owner = Window.GetWindow(this) ?? Application.Current.MainWindow,
        };
        // 关闭按钮用强调样式（与「查看更新日志」卡片按钮一致）
        dialog.SetResourceReference(ContentDialog.CloseButtonStyleProperty,
            iNKORE.UI.WPF.Modern.ThemeKeys.AccentButtonStyleKey);
        _ = dialog.ShowAsync();   // 先展示加载态，再异步回填正文

        try
        {
            var notes = await UpdateService.GetReleaseNotesAsync(vm.Settings, UpdateService.CurrentVersion);
            var text = notes == null || string.IsNullOrWhiteSpace(notes)
                ? "当前版本只有滚木日志😁"
                : notes.Trim();

            try
            {
                var view = await ChangelogMarkdownView.CreateAsync(480, 420);
                dialog.Closed += (_, _) => view.Dispose();
                dialog.Content = view.Host;
                await view.ShowMarkdownAsync(text);
            }
            catch (Exception ex)
            {
                App.Log("Update.MarkdownView", ex);
                dialog.Content = ChangelogMarkdownView.CreatePlainTextFallback(
                    text + "\n\n（Markdown 渲染不可用，已回退纯文本）");
            }
        }
        catch (Exception ex)
        {
            App.Log("Update.GetReleaseNotes", ex);
            dialog.Content = ChangelogMarkdownView.CreatePlainTextFallback(
                "获取更新日志失败：可能无法连接到 GitHub。");
        }
    }

    /// <summary>滚回到以前的版本：iuwm ContentDialog 先展示加载态，再回填 GitHub 全部版本单选列表（弹窗最大高度 500px）；
    /// 确认后静默关闭自动检查更新（防止回滚重启后自动升回最新版，仅浮动通知不弹窗），下载选中版本进入待安装态。</summary>
    private async void RollbackVersion_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;

        var loading = new TextBlock { Text = "正在获取版本列表…", Margin = new Thickness(8) };
        var dialog = new ContentDialog
        {
            Title = "滚回到以前的版本",
            Content = loading,
            PrimaryButtonText = "滚回到此版本",
            CloseButtonText = "取消",
            IsPrimaryButtonEnabled = false,   // 加载完成且选中版本前禁用确认
            Owner = Window.GetWindow(this) ?? Application.Current.MainWindow,
        };
        // 只限制白色卡片高度（模板 BackgroundElement.MaxHeight 走此 DynamicResource，默认 756），
        // 遮罩层不受影响仍铺满全窗；实例 Resources 查找优先于全局主题，不影响其它弹窗。
        dialog.Resources["ContentDialogMaxHeight"] = 500d;
        // 卡片最小宽度（模板 BackgroundElement.MinWidth 走此 DynamicResource，默认 320）
        dialog.Resources["ContentDialogMinWidth"] = 400d;
        // 「滚回到此版本」用强调样式，与其它弹窗主按钮一致
        dialog.SetResourceReference(iNKORE.UI.WPF.Modern.Controls.ContentDialog.PrimaryButtonStyleProperty,
            iNKORE.UI.WPF.Modern.ThemeKeys.AccentButtonStyleKey);
        var closing = dialog.ShowAsync();   // 先展示加载态，再异步回填列表（同「查看更新日志」模式）

        UpdateService.ReleaseInfo? selected = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var releases = await UpdateService.GetAllReleasesAsync(vm.Settings, timeout.Token);

            if (releases.Count == 0)
            {
                dialog.Content = new TextBlock { Text = "GitHub 上没有可回滚的版本。", Margin = new Thickness(8) };
            }
            else
            {
                var current = UpdateService.CurrentVersion;
                var panel = new StackPanel { Margin = new Thickness(4, 0, 4, 0) };
                foreach (var release in releases)
                {
                    var marks = new List<string>();
                    if (release.IsPrerelease)
                        marks.Add("预发布");
                    if (string.Equals(release.Tag.TrimStart('v', 'V'), current, StringComparison.OrdinalIgnoreCase))
                        marks.Add("当前版本");
                    var text = release.Tag
                        + (marks.Count > 0 ? $"（{string.Join("、", marks)}）" : "")
                        + (string.IsNullOrEmpty(release.PublishedAt) ? "" : $"　{release.PublishedAt}");

                    var option = new RadioButton
                    {
                        GroupName = "RollbackVersions",
                        Content = text,
                        Margin = new Thickness(0, 4, 0, 4),
                    };
                    var captured = release;   // foreach 变量闭包安全
                    option.Checked += (_, _) =>
                    {
                        selected = captured;
                        dialog.IsPrimaryButtonEnabled = true;
                    };
                    panel.Children.Add(option);
                }
                dialog.Content = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = panel,
                };
            }
        }
        catch (Exception ex)
        {
            App.Log("Update.GetReleases", ex);
            dialog.Content = new TextBlock
            {
                Text = "获取版本列表失败：可能无法连接到 GitHub。",
                Margin = new Thickness(8),
                TextWrapping = TextWrapping.Wrap,
            };
        }

        if (await closing != ContentDialogResult.Primary || selected is not { } target)
            return;

        // 回滚后若自动检查仍开启，下次启动会自动下载最新版并在退出时装回 → 静默关闭，仅浮动通知。
        if (vm.Settings.IsAutoCheckUpdate)
        {
            vm.Settings.IsAutoCheckUpdate = false;   // 先写回设置（AppSettings 无 INPC，不依赖绑定时序）
            AutoUpdateToggle.IsOn = false;            // 显式回填开关 UI（触发 Toggled 会再次存盘，同值无害）
            SettingsService.Save(vm.Settings);
            ShowFloatingTipFromOwner("已关闭自动检查更新，避免自动升回最新版本", InfoBarSeverity.Warning);
        }

        await UpdateService.RunRollbackAsync(vm.Settings, target, ShowFloatingTipFromOwner);
    }

    // ────────── 默认选项（PDF 阅读 / 画板书写）──────────

    /// <summary>PDF 默认选项回填：颜色下拉按笔模式重建、粗细/不透明度按对应记忆槽回填、显隐联动。</summary>
    private void RefreshDefaultPdfControls()
    {
        if (Vm is not { } vm) return;
        int mode = Math.Clamp(vm.Settings.DefaultPdfPenMode, 0, 3);
        bool highlighter = mode == 2;
        bool laser = mode == 3;
        _syncingDefaultOptions = true;
        RefreshDefaultPdfColorItems();   // 按笔模式填充 11 个颜色名称并选中当前色号
        double width = highlighter ? vm.Settings.DefaultPdfHighlighterWidth
            : laser ? vm.Settings.DefaultPdfLaserWidth
            : vm.Settings.DefaultPdfPenWidth;
        SliderDefaultPdfPenWidth.Value = Math.Clamp(width, 1, 30);
        SliderDefaultPdfAlpha.Value = Math.Clamp(vm.Settings.DefaultPdfHighlighterAlpha, 20, 240);
        SliderDefaultEraserSizePdf.Value = Math.Clamp(vm.Settings.DefaultPdfEraserSize, 1, 30);
        _syncingDefaultOptions = false;
        DefaultPdfPenWidthValue.Text = ((int)SliderDefaultPdfPenWidth.Value).ToString();
        DefaultPdfAlphaValue.Text = ((int)SliderDefaultPdfAlpha.Value).ToString();
        DefaultEraserSizeValuePdf.Text = ((int)SliderDefaultEraserSizePdf.Value).ToString();
        CardDefaultPdfAlpha.Visibility = highlighter ? Visibility.Visible : Visibility.Collapsed;
    }

    private static readonly string[] DefaultPdfColorNames =
        { "黑", "白", "粉", "红", "橙", "黄", "浅绿", "深绿", "浅蓝", "深蓝", "紫" };
    private static readonly int[] DefaultPdfColorKeys =
        { 0, 5, 6, 1, 8, 4, 11, 2, 3, 9, 10 };

    /// <summary>PDF 默认笔颜色回填：填充 11 个固定色名称并选中当前笔模式对应的记忆色号。</summary>
    private void RefreshDefaultPdfColorItems()
    {
        if (Vm is not { } vm) return;
        int color = vm.Settings.DefaultPdfPenMode switch
        {
            2 => InkToolViewModel.NormalizeLegacyHighlighterColor(vm.Settings.DefaultPdfHighlighterColor),
            3 => Math.Clamp(vm.Settings.DefaultPdfLaserColor, 0, 11),
            _ => Math.Clamp(vm.Settings.DefaultPdfPenColor, 0, 11),
        };
        bool wasSyncing = _syncingDefaultOptions;
        _syncingDefaultOptions = true;
        ComboBoxDefaultPdfPenColor.Items.Clear();
        foreach (var name in DefaultPdfColorNames)
            ComboBoxDefaultPdfPenColor.Items.Add(name);
        int index = Array.IndexOf(DefaultPdfColorKeys, color);
        ComboBoxDefaultPdfPenColor.SelectedIndex = index >= 0 ? index : 0;
        _syncingDefaultOptions = wasSyncing;
    }

    /// <summary>画板默认选项回填（笔模式/粗细/不透明度/画布颜色）。</summary>
    private void RefreshDefaultBoardControls()
    {
        if (Vm is not { } vm) return;
        var d = vm.Settings.Board.Defaults;
        _syncingDefaultOptions = true;
        double boardWidth = d.PenKind == 2 ? d.HighlighterWidth : d.PenKind == 3 ? d.LaserWidth : d.PenWidth;
        SliderDefaultBoardPenWidth.Value = Math.Clamp(boardWidth * 2, 1, 30);
        SliderDefaultBoardAlpha.Value = Math.Clamp(d.HighlighterAlpha, 20, 240);
        SliderDefaultEraserSizeBoard.Value = Math.Clamp(d.EraserSize, 1, 30);
        ComboBoxDefaultBoardCanvas.SelectedIndex = vm.Settings.Board.Canvas.UsingWhiteboard ? 1 : 0;
        _syncingDefaultOptions = false;
        DefaultBoardPenWidthValue.Text = ((int)SliderDefaultBoardPenWidth.Value).ToString();
        DefaultBoardAlphaValue.Text = ((int)SliderDefaultBoardAlpha.Value).ToString();
        DefaultEraserSizeValueBoard.Text = ((int)SliderDefaultEraserSizeBoard.Value).ToString();
        CardDefaultBoardAlpha.Visibility = d.PenKind == 2 ? Visibility.Visible : Visibility.Collapsed;
        UpdateBoardTwoFingerDimState();   // 页面加载回填多指书写的初始状态（绑定不触发 Toggled，需显式同步）
    }

    /// <summary>多指书写联动变暗（对齐手势菜单 CheckEnableTwoFingerGestureBtnColorPrompt）：
    /// 开 → 三张双指卡片 Opacity 0.5；关 → 恢复 1。仅变暗不禁点。</summary>
    private void UpdateBoardTwoFingerDimState()
    {
        double o = ToggleDefaultBoardMultiTouch.IsOn ? 0.5 : 1;
        CardDefaultBoardTwoFingerPan.Opacity = o;
        CardDefaultBoardTwoFingerZoom.Opacity = o;
        CardDefaultBoardTwoFingerRotate.Opacity = o;
    }

    /// <summary>橡皮粗细/灵敏度卡片：PDF / 画板各自按自己的橡皮模式判定
    /// （粗细在智能擦(0)/面积擦(1)显示，灵敏度仅在智能擦(0)显示；墨迹擦(2)两者都隐藏）。</summary>
    private void UpdateDefaultEraserSizeVisibility()
    {
        if (Vm is not { } vm) return;
        int pdfMode = Math.Clamp(vm.Settings.DefaultPdfEraserMode, 0, 2);
        int boardMode = Math.Clamp(vm.Settings.Board.Defaults.EraserMode, 0, 2);
        CardDefaultEraserSizePdf.Visibility = pdfMode != 2 ? Visibility.Visible : Visibility.Collapsed;
        CardDefaultEraserSizeBoard.Visibility = boardMode != 2 ? Visibility.Visible : Visibility.Collapsed;
        CardDefaultEraserSensitivityPdf.Visibility = pdfMode == 0 ? Visibility.Visible : Visibility.Collapsed;
        CardDefaultEraserSensitivityBoard.Visibility = boardMode == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>默认笔模式切换：写设置 → 重建颜色下拉 → 按新模式重载粗细/不透明度 → 显隐联动。</summary>
    private void ComboBoxDefaultPdfPenMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm || ComboBoxDefaultPdfPenMode.SelectedIndex < 0)
            return;
        int mode = Math.Clamp(ComboBoxDefaultPdfPenMode.SelectedIndex, 0, 3);
        if (vm.Settings.DefaultPdfPenMode != mode)
        {
            vm.Settings.DefaultPdfPenMode = mode;
            SettingsService.Save(vm.Settings);
        }
        RefreshDefaultPdfControls();
    }

    /// <summary>默认笔颜色：下拉选择写入当前笔模式对应的记忆色号并保存。</summary>
    private void ComboBoxDefaultPdfPenColor_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        int index = ComboBoxDefaultPdfPenColor.SelectedIndex;
        if (index < 0 || index >= DefaultPdfColorKeys.Length) return;
        int color = DefaultPdfColorKeys[index];
        if (vm.Settings.DefaultPdfPenMode == 2)
        {
            if (vm.Settings.DefaultPdfHighlighterColor == color) return;
            vm.Settings.DefaultPdfHighlighterColor = color;
        }
        else if (vm.Settings.DefaultPdfPenMode == 3)
        {
            if (vm.Settings.DefaultPdfLaserColor == color) return;
            vm.Settings.DefaultPdfLaserColor = color;
        }
        else
        {
            if (vm.Settings.DefaultPdfPenColor == color) return;
            vm.Settings.DefaultPdfPenColor = color;
        }
        SettingsService.Save(vm.Settings);
    }

    /// <summary>默认笔粗细：荧光笔时写荧光笔粗细，否则写硬笔/软笔粗细。</summary>
    private void SliderDefaultPdfPenWidth_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        double width = Math.Clamp((int)Math.Round(e.NewValue), 1, 30);
        DefaultPdfPenWidthValue.Text = width.ToString("0");
        if (vm.Settings.DefaultPdfPenMode == 2)
        {
            if (Math.Abs(vm.Settings.DefaultPdfHighlighterWidth - width) < 0.001) return;
            vm.Settings.DefaultPdfHighlighterWidth = width;
        }
        else if (vm.Settings.DefaultPdfPenMode == 3)
        {
            if (Math.Abs(vm.Settings.DefaultPdfLaserWidth - width) < 0.001) return;
            vm.Settings.DefaultPdfLaserWidth = width;
        }
        else
        {
            if (Math.Abs(vm.Settings.DefaultPdfPenWidth - width) < 0.001) return;
            vm.Settings.DefaultPdfPenWidth = width;
        }
        SettingsService.Save(vm.Settings);
    }

    /// <summary>默认荧光笔不透明度（20~240）。</summary>
    private void SliderDefaultPdfAlpha_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        int alpha = Math.Clamp((int)Math.Round(e.NewValue), 20, 240);
        DefaultPdfAlphaValue.Text = alpha.ToString();
        if (vm.Settings.DefaultPdfHighlighterAlpha == alpha) return;
        vm.Settings.DefaultPdfHighlighterAlpha = alpha;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>画板默认笔模式切换：写设置 → 按新模式重载粗细滑块 → 不透明度显隐联动。</summary>
    private void ComboBoxDefaultBoardPenMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm || ComboBoxDefaultBoardPenMode.SelectedIndex < 0)
            return;
        int kind = Math.Clamp(ComboBoxDefaultBoardPenMode.SelectedIndex, 0, 3);
        if (vm.Settings.Board.Defaults.PenKind != kind)
        {
            vm.Settings.Board.Defaults.PenKind = kind;
            SettingsService.Save(vm.Settings);
        }
        RefreshDefaultBoardControls();
    }

    /// <summary>画板默认笔粗细：滑块值 1~30，存储 = 滑块值一半（荧光笔写荧光笔粗细，激光笔写激光笔粗细）。</summary>
    private void SliderDefaultBoardPenWidth_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        int slider = Math.Clamp((int)Math.Round(e.NewValue), 1, 30);
        DefaultBoardPenWidthValue.Text = slider.ToString();
        double half = slider / 2.0;
        var d = vm.Settings.Board.Defaults;
        if (d.PenKind == 2)
        {
            if (Math.Abs(d.HighlighterWidth - half) < 0.001) return;
            d.HighlighterWidth = half;
        }
        else if (d.PenKind == 3)
        {
            if (Math.Abs(d.LaserWidth - half) < 0.001) return;
            d.LaserWidth = half;
        }
        else
        {
            if (Math.Abs(d.PenWidth - half) < 0.001) return;
            d.PenWidth = half;
        }
        SettingsService.Save(vm.Settings);
    }

    /// <summary>画板默认荧光笔不透明度（20~240）。</summary>
    private void SliderDefaultBoardAlpha_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        int alpha = Math.Clamp((int)Math.Round(e.NewValue), 20, 240);
        DefaultBoardAlphaValue.Text = alpha.ToString();
        var d = vm.Settings.Board.Defaults;
        if (d.HighlighterAlpha == alpha) return;
        d.HighlighterAlpha = alpha;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>画布默认颜色（黑板/白板）：写既有 board.canvas.usingWhiteboard，下一次进入画板生效。</summary>
    private void ComboBoxDefaultBoardCanvas_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm || ComboBoxDefaultBoardCanvas.SelectedIndex < 0)
            return;
        bool white = ComboBoxDefaultBoardCanvas.SelectedIndex == 1;
        if (vm.Settings.Board.Canvas.UsingWhiteboard == white) return;
        vm.Settings.Board.Canvas.UsingWhiteboard = white;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>PDF 默认橡皮模式：写 PDF 专属设置 → PDF 橡皮粗细/灵敏度卡片显隐联动（与画板独立）。</summary>
    private void DefaultPdfEraserMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm || sender is not ComboBox combo || combo.SelectedIndex < 0)
            return;
        if (vm.Settings.DefaultPdfEraserMode != combo.SelectedIndex)
        {
            vm.Settings.DefaultPdfEraserMode = combo.SelectedIndex;
            SettingsService.Save(vm.Settings);
        }
        UpdateDefaultEraserSizeVisibility();
    }

    /// <summary>PDF 默认橡皮灵敏度（低/中/高）：写设置并保存。</summary>
    private void DefaultPdfEraserSensitivity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm || sender is not ComboBox combo || combo.SelectedIndex < 0)
            return;
        int sensitivity = Math.Clamp(combo.SelectedIndex, 0, 2);
        if (vm.Settings.DefaultPdfEraserSensitivity == sensitivity) return;
        vm.Settings.DefaultPdfEraserSensitivity = sensitivity;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>画板默认橡皮灵敏度（低/中/高）：写设置并保存。</summary>
    private void DefaultBoardEraserSensitivity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm || sender is not ComboBox combo || combo.SelectedIndex < 0)
            return;
        int sensitivity = Math.Clamp(combo.SelectedIndex, 0, 2);
        if (vm.Settings.Board.Defaults.EraserSensitivity == sensitivity) return;
        vm.Settings.Board.Defaults.EraserSensitivity = sensitivity;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>画板默认橡皮模式：写画板专属设置 → 画板橡皮粗细卡片显隐联动（与 PDF 独立）。</summary>
    private void DefaultBoardEraserMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm || sender is not ComboBox combo || combo.SelectedIndex < 0)
            return;
        if (vm.Settings.Board.Defaults.EraserMode != combo.SelectedIndex)
        {
            vm.Settings.Board.Defaults.EraserMode = combo.SelectedIndex;
            SettingsService.Save(vm.Settings);
        }
        UpdateDefaultEraserSizeVisibility();
    }

    /// <summary>PDF 默认橡皮粗细（与画板独立）：刷新 PDF 数值提示并落盘。</summary>
    private void DefaultPdfEraserSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        int size = Math.Clamp((int)Math.Round(e.NewValue), 1, 30);
        DefaultEraserSizeValuePdf.Text = size.ToString();
        if (vm.Settings.DefaultPdfEraserSize == size) return;
        vm.Settings.DefaultPdfEraserSize = size;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>画板默认橡皮粗细（与 PDF 独立）：刷新画板数值提示并落盘。</summary>
    private void DefaultBoardEraserSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        int size = Math.Clamp((int)Math.Round(e.NewValue), 1, 30);
        DefaultEraserSizeValueBoard.Text = size.ToString();
        if (vm.Settings.Board.Defaults.EraserSize == size) return;
        vm.Settings.Board.Defaults.EraserSize = size;
        SettingsService.Save(vm.Settings);
    }

    /// <summary>默认选项的开关类（固定图形菜单/缩略图/多指/双指）由绑定写值，此处只负责落盘。</summary>
    private void DefaultOptionToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingDefaultOptions || Vm is not { } vm) return;
        if (ReferenceEquals(sender, ToggleDefaultBoardMultiTouch)) UpdateBoardTwoFingerDimState();
        SettingsService.Save(vm.Settings);
    }
}