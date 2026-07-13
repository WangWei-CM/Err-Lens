using Microsoft.VisualStudio.Shell;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Drawing.Design;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;
using System.Windows.Media;
using Task = System.Threading.Tasks.Task;

namespace Err_Lens
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [ProvideOptionPage(typeof(ErrLensOptionsPage), "Err Lens", "Appearance", 0, 0, true)]
    [ProvideAutoLoad(Microsoft.VisualStudio.VSConstants.UICONTEXT.NoSolution_string, PackageAutoLoadFlags.BackgroundLoad)]
    [Guid(Err_LensPackage.PackageGuidString)]
    public sealed class Err_LensPackage : AsyncPackage
    {
        public const string PackageGuidString = "df11fb1e-d8ed-4756-9d5d-5f454e386c88";

        internal static Err_LensPackage Instance { get; private set; }

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            Instance = this;
            ErrLensRuntimeOptions.Apply((ErrLensOptionsPage)GetDialogPage(typeof(ErrLensOptionsPage)));

            // Keep the persisted "Show Messages" switch in sync when the hotkey flips visibility, so the
            // options page always reflects the current mode (and the choice survives restarts).
            ErrLensRuntimeOptions.VisibilityChanged += OnVisibilityChangedPersist;
        }

        private void OnVisibilityChangedPersist(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var page = (ErrLensOptionsPage)GetDialogPage(typeof(ErrLensOptionsPage));
            bool current = ErrLensRuntimeOptions.MessagesVisible;
            if (page.ShowMessages != current)
            {
                page.ShowMessages = current;
                page.SaveSettingsToStorage();
            }
        }
    }

    internal static class ErrLensUiLanguage
    {
        public static bool IsChinese
        {
            get
            {
                string language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                return string.Equals(language, "zh", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
    internal sealed class LocalizedCategoryAttribute : CategoryAttribute
    {
        private readonly string _english;
        private readonly string _chinese;

        public LocalizedCategoryAttribute(string english, string chinese)
            : base(english)
        {
            _english = english;
            _chinese = chinese;
        }

        protected override string GetLocalizedString(string value)
        {
            return ErrLensUiLanguage.IsChinese ? _chinese : _english;
        }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
    internal sealed class LocalizedDisplayNameAttribute : DisplayNameAttribute
    {
        private readonly string _english;
        private readonly string _chinese;

        public LocalizedDisplayNameAttribute(string english, string chinese)
            : base(english)
        {
            _english = english;
            _chinese = chinese;
        }

        public override string DisplayName => ErrLensUiLanguage.IsChinese ? _chinese : _english;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
    internal sealed class LocalizedDescriptionAttribute : DescriptionAttribute
    {
        private readonly string _english;
        private readonly string _chinese;

        public LocalizedDescriptionAttribute(string english, string chinese)
            : base(english)
        {
            _english = english;
            _chinese = chinese;
        }

        public override string Description => ErrLensUiLanguage.IsChinese ? _chinese : _english;
    }

    public sealed class ErrLensOptionsPage : DialogPage
    {
        [LocalizedCategory("Colors", "颜色")]
        [LocalizedDisplayName("Error Highlight Color", "错误高亮颜色")]
        [LocalizedDescription("Background highlight color for errors. Use #RRGGBB, #AARRGGBB, or A,R,G,B.", "错误背景高亮颜色，支持 #RRGGBB、#AARRGGBB 或 A,R,G,B。")]
        [DefaultValue("#FF3838")]
        public string ErrorColor { get; set; } = "#FF3838";

        [LocalizedCategory("Colors", "颜色")]
        [LocalizedDisplayName("Warning Highlight Color", "警告高亮颜色")]
        [LocalizedDescription("Background highlight color for warnings. Use #RRGGBB, #AARRGGBB, or A,R,G,B.", "警告背景高亮颜色，支持 #RRGGBB、#AARRGGBB 或 A,R,G,B。")]
        [DefaultValue("#DB8B00")]
        public string WarningColor { get; set; } = "#DB8B00";

        [LocalizedCategory("Colors", "颜色")]
        [LocalizedDisplayName("Hint Highlight Color", "提示高亮颜色")]
        [LocalizedDescription("Background highlight color for hints/suggestions. Use #RRGGBB, #AARRGGBB, or A,R,G,B.", "提示/建议背景高亮颜色，支持 #RRGGBB、#AARRGGBB 或 A,R,G,B。")]
        [DefaultValue("#008AE0")]
        public string HintColor { get; set; } = "#008AE0";

        [LocalizedCategory("Colors", "颜色")]
        [LocalizedDisplayName("Message Text Color", "消息文字颜色")]
        [LocalizedDescription("Text color for diagnostic messages. The default white can be unreadable on light backgrounds—pick a dark color in that case. Use #RRGGBB, #AARRGGBB, or A,R,G,B. (Ignored when 'Color Message' is on, which colors text by severity.)", "诊断消息的文字颜色。默认白色在浅色背景上可能难以辨认，此时请选择深色。支持 #RRGGBB、#AARRGGBB 或 A,R,G,B。（当开启“着色消息”按级别着色文字时此项无效。）")]
        [DefaultValue("#FFFFFF")]
        public string MessageTextColor { get; set; } = "#FFFFFF";

        // Inputs: persisted Visual Studio option values for each diagnostic severity.
        // Processing: DialogPage renders bool properties as check boxes automatically, so each
        // property maps directly to a visibility toggle in Tools > Options.
        // Return behavior: properties return the stored setting value; no method return is used.
        [LocalizedCategory("Visibility", "可见性")]
        [LocalizedDisplayName("Show Hints", "显示提示")]
        [LocalizedDescription("Show hint/suggestion highlights and messages.", "是否显示提示/建议高亮与消息。")]
        [DefaultValue(true)]
        public bool ShowHints { get; set; } = true;

        [LocalizedCategory("Visibility", "可见性")]
        [LocalizedDisplayName("Show Warnings", "显示警告")]
        [LocalizedDescription("Show warning highlights and messages.", "是否显示警告高亮与消息。")]
        [DefaultValue(true)]
        public bool ShowWarnings { get; set; } = true;

        [LocalizedCategory("Visibility", "可见性")]
        [LocalizedDisplayName("Show Errors", "显示错误")]
        [LocalizedDescription("Show error highlights and messages.", "是否显示错误高亮与消息。")]
        [DefaultValue(true)]
        public bool ShowErrors { get; set; } = true;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Use Gradient Background", "使用渐变背景")]
        [LocalizedDescription("Use gradient fill for line highlights. Turn off to use solid fill.", "行高亮使用渐变填充，关闭后使用纯色填充。")]
        [DefaultValue(true)]
        public bool UseGradientBackground { get; set; } = true;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Line Gradient Left Alpha", "行渐变左侧 Alpha")]
        [LocalizedDescription("Left-side alpha for line highlight. Range: 0-255 (0 = fully transparent, 255 = fully opaque).", "行高亮左侧 Alpha 值，支持范围 0-255（0=完全透明，255=完全不透明）。")]
        [DefaultValue(28)]
        public int LineGradientLeftAlpha { get; set; } = 28;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Line Gradient Right Alpha", "行渐变右侧 Alpha")]
        [LocalizedDescription("Right-side alpha for line highlight. Range: 0-255 (0 = fully transparent, 255 = fully opaque).", "行高亮右侧 Alpha 值，支持范围 0-255（0=完全透明，255=完全不透明）。")]
        [DefaultValue(140)]
        public int LineGradientRightAlpha { get; set; } = 140;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Fill Message Background", "填充消息背景")]
        [LocalizedDescription("Fill message badge with severity color. Turn off to show text without a badge background.", "用错误级别颜色填充消息背景，关闭后仅显示文字。")]
        [DefaultValue(true)]
        public bool FillMessageBackground { get; set; } = true;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Use Line Outline Instead Of Fill", "使用线框代替填充")]
        [LocalizedDescription("Draw a colored outline around the line instead of filling the whole line background.", "用彩色线框描边行而不是整行填充。")]
        [DefaultValue(false)]
        public bool UseLineOutlineInsteadOfFill { get; set; } = false;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Line Outline Thickness", "线框粗细")]
        [LocalizedDescription("Outline thickness when line outline mode is enabled. Range: 0.5-12.0.", "启用线框模式时的描边粗细，支持范围 0.5-12.0。")]
        [DefaultValue(2.5d)]
        public double LineOutlineThickness { get; set; } = 2.5d;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Enable Line And Box Coloring", "启用行与消息框着色")]
        [LocalizedDescription("Turn off to disable all row/message background coloring and render only colored diagnostic text.", "关闭后禁用行和消息框背景着色，仅显示着色文字。")]
        [DefaultValue(true)]
        public bool EnableLineAndBoxColoring { get; set; } = true;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Color Message", "着色消息")]
        [LocalizedDescription("Color diagnostic text using error/warning/hint colors.", "使用错误/警告/提示三种颜色绘制消息文字。")]
        [DefaultValue(false)]
        public bool ColorMessageText { get; set; } = false;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Message Font Family", "消息字体")]
        [LocalizedDescription("Font family used to render diagnostic text (for example: Consolas, Microsoft YaHei UI).", "用于绘制诊断消息的字体名称（例如：Consolas、Microsoft YaHei UI）。")]
        [DefaultValue("Consolas")]
        public string MessageFontFamily { get; set; } = "Consolas";

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Message Font Size", "消息字号")]
        [LocalizedDescription("Font size used to render diagnostic text.", "用于绘制诊断消息的字号。")]
        [DefaultValue(11d)]
        public double MessageFontSize { get; set; } = 11d;

        [LocalizedCategory("Appearance", "外观")]
        [LocalizedDisplayName("Tooltip Max Lines", "悬停提示最大行数")]
        [LocalizedDescription("Maximum number of visual lines shown in the full-message tooltip. Range: 1-50.", "完整消息悬停提示最多显示的视觉行数，支持范围 1-50。")]
        [DefaultValue(3)]
        public int TooltipLineCount { get; set; } = 3;

        // Inputs: a key chord typed by the user, written as modifiers joined by '+', e.g. "Alt+H",
        // "Ctrl+Shift+M". Leave blank to disable the toggle hotkey entirely.
        // Processing: parsed at apply time into a key + modifier mask that the editor key processor
        // compares against live keystrokes to show or hide every Err Lens adornment at once.
        // Return behavior: returns the stored hotkey string for the options grid.
        [LocalizedCategory("Shortcuts", "快捷键")]
        [LocalizedDisplayName("Toggle Messages Hotkey", "显示/隐藏快捷键")]
        [LocalizedDescription("Key chord that shows or hides all Err Lens highlights and messages at once. Empty (disabled) by default to avoid conflicts—click the '...' button and press the keys you want to set one; Delete clears it.", "用于一次性显示或隐藏所有 Err Lens 高亮与消息的快捷键。默认留空（禁用）以避免冲突——点击 “...” 按钮后按下想要的组合键即可设置；按 Delete 清除。")]
        [DefaultValue("")]
        [Editor(typeof(HotkeyUITypeEditor), typeof(UITypeEditor))]
        public string ToggleMessagesHotkey { get; set; } = "";

        // Inputs: persisted master visibility state shared with the toggle hotkey.
        // Processing: true shows every Err Lens highlight and message (full mode); false switches to dot
        // mode, where lines with diagnostics show only a small right-side indicator dot. The hotkey flips
        // this same value, and hotkey changes are written back here so the two stay in sync.
        // Return behavior: returns the stored flag for the options grid.
        [LocalizedCategory("Shortcuts", "快捷键")]
        [LocalizedDisplayName("Show Messages", "显示消息")]
        [LocalizedDescription("Master switch shared with the toggle hotkey. On: show all highlights and messages. Off: dot mode — each diagnostic line shows only a small dot on the right (hover to read, click to reveal that line).", "与快捷键联动的总开关。开启：显示所有高亮与消息；关闭：圆点模式——每个有诊断的行右侧仅显示一个小圆点（悬停查看、点击展开该行）。")]
        [DefaultValue(true)]
        public bool ShowMessages { get; set; } = true;

        // Inputs: persisted choice for dot-mode line coloring.
        // Processing: when true, diagnostic lines collapsed to an indicator dot still paint their line
        // background highlight following the normal coloring rules; when false they show only the dot.
        // Return behavior: returns the stored flag for the options grid.
        [LocalizedCategory("Shortcuts", "快捷键")]
        [LocalizedDisplayName("Show Line Color When Minimized", "最小化后显示行颜色")]
        [LocalizedDescription("In dot mode (messages hidden), still paint the line background highlight following the normal coloring rules even though messages are collapsed to a dot. Off: minimized lines show only the dot.", "在圆点模式（消息已隐藏）下，即使消息已缩为圆点，仍按常规着色规则绘制行背景高亮。关闭时：最小化的行仅显示圆点。")]
        [DefaultValue(false)]
        public bool ShowLineColorWhenMinimized { get; set; } = false;

        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);
            ErrLensRuntimeOptions.Apply(this);
        }
    }

    internal static class ErrLensRuntimeOptions
    {
        private static readonly object Gate = new object();

        private static int _version;
        private static ErrLensColorPalette _current = ErrLensColorPalette.Default;

        // Runtime toggle state: whether Err Lens adornments are currently shown (full mode) or collapsed
        // to indicator dots (dot mode), plus the parsed hotkey that flips that state. This mirrors the
        // persisted "Show Messages" option, so it is initialized from and written back to the options page.
        private static bool _messagesVisible = true;
        private static Key _toggleKey = Key.None;
        private static ModifierKeys _toggleModifiers = ModifierKeys.None;

        public static event EventHandler OptionsChanged;

        // Raised whenever the master show/hide state changes so every editor view can redraw.
        public static event EventHandler VisibilityChanged;

        public static int Version
        {
            get
            {
                lock (Gate)
                {
                    return _version;
                }
            }
        }

        public static ErrLensColorPalette Current
        {
            get
            {
                lock (Gate)
                {
                    return _current;
                }
            }
        }

        public static void Apply(ErrLensOptionsPage page)
        {
            ErrLensColorPalette palette = page == null
                ? ErrLensColorPalette.Default
                : ErrLensColorPalette.From(page);

            ParseHotkey(page?.ToggleMessagesHotkey, out Key toggleKey, out ModifierKeys toggleModifiers);
            bool messagesVisible = page?.ShowMessages ?? true;

            bool visibilityChanged;
            lock (Gate)
            {
                _current = palette;
                _toggleKey = toggleKey;
                _toggleModifiers = toggleModifiers;
                visibilityChanged = _messagesVisible != messagesVisible;
                _messagesVisible = messagesVisible;
                unchecked
                {
                    _version++;
                }
            }

            OptionsChanged?.Invoke(null, EventArgs.Empty);

            // Changing the switch in the options page must behave exactly like pressing the hotkey.
            if (visibilityChanged)
            {
                VisibilityChanged?.Invoke(null, EventArgs.Empty);
            }
        }

        // Inputs: whether Err Lens adornments are currently rendered.
        // Processing: read under the shared gate so render callers see a consistent snapshot.
        // Return behavior: true when adornments should be drawn, false when hidden by the toggle.
        public static bool MessagesVisible
        {
            get
            {
                lock (Gate)
                {
                    return _messagesVisible;
                }
            }
        }

        // Inputs: a toggle request from the editor key processor.
        // Processing: flips the master visibility flag and notifies all live views.
        // Return behavior: no value is returned; views redraw via VisibilityChanged.
        public static void ToggleMessagesVisible()
        {
            lock (Gate)
            {
                _messagesVisible = !_messagesVisible;
            }

            VisibilityChanged?.Invoke(null, EventArgs.Empty);
        }

        // Inputs: a key and active modifier mask captured from a live keystroke.
        // Processing: compares them against the configured toggle hotkey under the shared gate.
        // Return behavior: true when the keystroke matches the configured (non-empty) hotkey.
        public static bool MatchesToggleHotkey(Key key, ModifierKeys modifiers)
        {
            lock (Gate)
            {
                return _toggleKey != Key.None && key == _toggleKey && modifiers == _toggleModifiers;
            }
        }

        // Inputs: a hotkey string such as "Alt+H" or "Ctrl+Shift+M" (null/blank disables the hotkey).
        // Processing: splits on '+', accumulates modifier tokens, and converts the final token to a Key.
        // Return behavior: outputs Key.None / ModifierKeys.None when the string is empty or invalid.
        private static void ParseHotkey(string text, out Key key, out ModifierKeys modifiers)
        {
            key = Key.None;
            modifiers = ModifierKeys.None;

            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            Key parsedKey = Key.None;
            ModifierKeys parsedModifiers = ModifierKeys.None;

            foreach (string rawToken in text.Split('+'))
            {
                string token = rawToken.Trim();
                if (token.Length == 0)
                {
                    continue;
                }

                switch (token.ToLowerInvariant())
                {
                    case "ctrl":
                    case "control":
                        parsedModifiers |= ModifierKeys.Control;
                        break;
                    case "alt":
                        parsedModifiers |= ModifierKeys.Alt;
                        break;
                    case "shift":
                        parsedModifiers |= ModifierKeys.Shift;
                        break;
                    case "win":
                    case "windows":
                        parsedModifiers |= ModifierKeys.Windows;
                        break;
                    default:
                        if (!TryParseKey(token, out parsedKey))
                        {
                            // Unrecognized token: treat the whole chord as disabled rather than guess.
                            return;
                        }

                        break;
                }
            }

            key = parsedKey;
            modifiers = parsedModifiers;
        }

        // Inputs: a single key token such as "H", "F8", or "Space".
        // Processing: defers to the WPF KeyConverter so VS-style key names are accepted.
        // Return behavior: true with the parsed Key on success; false on any conversion failure.
        private static bool TryParseKey(string token, out Key key)
        {
            key = Key.None;

            try
            {
                object converted = new KeyConverter().ConvertFromInvariantString(token);
                if (converted is Key parsed)
                {
                    key = parsed;
                    return true;
                }
            }
            catch
            {
                return false;
            }

            return false;
        }
    }

    internal sealed class ErrLensColorPalette
    {
        // Inputs: built-in colors and visibility flags used before user settings are loaded.
        // Processing: default values are copied into immutable palette instances for render-time reads.
        // Return behavior: exposes a reusable default palette object.
        public static readonly ErrLensColorPalette Default = new ErrLensColorPalette(
            Color.FromArgb(0xFF, 0xFF, 0x38, 0x38),
            Color.FromArgb(0xFF, 0xDB, 0x8B, 0x00),
            Color.FromArgb(0xFF, 0x00, 0x8A, 0xE0),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            true,
            true,
            true,
            true,
            28,
            140,
            2.5d,
            true,
            false,
            true,
            false,
            "Consolas",
            11d,
            false,
            3);

        // Inputs: validated color, visibility, layout, and font settings from the options page.
        // Processing: stores values in immutable properties so editor rendering can read a stable snapshot.
        // Return behavior: constructors do not return a value; the initialized palette instance is the result.
        public ErrLensColorPalette(
            Color errorColor,
            Color warningColor,
            Color hintColor,
            Color messageTextColor,
            bool showHints,
            bool showWarnings,
            bool showErrors,
            bool useGradientBackground,
            byte lineGradientLeftAlpha,
            byte lineGradientRightAlpha,
            double lineOutlineThickness,
            bool fillMessageBackground,
            bool useLineOutlineInsteadOfFill,
            bool enableLineAndBoxColoring,
            bool colorMessageText,
            string messageFontFamily,
            double messageFontSize,
            bool showLineColorWhenMinimized,
            int tooltipLineCount)
        {
            ErrorColor = errorColor;
            WarningColor = warningColor;
            HintColor = hintColor;
            MessageTextColor = messageTextColor;
            ShowHints = showHints;
            ShowWarnings = showWarnings;
            ShowErrors = showErrors;
            UseGradientBackground = useGradientBackground;
            LineGradientLeftAlpha = lineGradientLeftAlpha;
            LineGradientRightAlpha = lineGradientRightAlpha;
            LineOutlineThickness = lineOutlineThickness;
            FillMessageBackground = fillMessageBackground;
            UseLineOutlineInsteadOfFill = useLineOutlineInsteadOfFill;
            EnableLineAndBoxColoring = enableLineAndBoxColoring;
            ColorMessageText = colorMessageText;
            MessageFontFamily = messageFontFamily;
            MessageFontSize = messageFontSize;
            ShowLineColorWhenMinimized = showLineColorWhenMinimized;
            TooltipLineCount = tooltipLineCount;
        }

        public Color ErrorColor { get; }

        public Color WarningColor { get; }

        public Color HintColor { get; }

        public Color MessageTextColor { get; }

        public bool ShowHints { get; }

        public bool ShowWarnings { get; }

        public bool ShowErrors { get; }

        public bool UseGradientBackground { get; }

        public byte LineGradientLeftAlpha { get; }

        public byte LineGradientRightAlpha { get; }

        public double LineOutlineThickness { get; }

        public bool FillMessageBackground { get; }

        public bool UseLineOutlineInsteadOfFill { get; }

        public bool EnableLineAndBoxColoring { get; }

        public bool ColorMessageText { get; }

        public string MessageFontFamily { get; }

        public double MessageFontSize { get; }

        public bool ShowLineColorWhenMinimized { get; }

        public int TooltipLineCount { get; }

        public static ErrLensColorPalette From(ErrLensOptionsPage page)
        {
            return new ErrLensColorPalette(
                ParseColor(page.ErrorColor, Default.ErrorColor),
                ParseColor(page.WarningColor, Default.WarningColor),
                ParseColor(page.HintColor, Default.HintColor),
                ParseColor(page.MessageTextColor, Default.MessageTextColor),
                page.ShowHints,
                page.ShowWarnings,
                page.ShowErrors,
                page.UseGradientBackground,
                ParseAlpha(page.LineGradientLeftAlpha, Default.LineGradientLeftAlpha),
                ParseAlpha(page.LineGradientRightAlpha, Default.LineGradientRightAlpha),
                ParseLineOutlineThickness(page.LineOutlineThickness, Default.LineOutlineThickness),
                page.FillMessageBackground,
                page.UseLineOutlineInsteadOfFill,
                page.EnableLineAndBoxColoring,
                page.ColorMessageText,
                NormalizeFontFamily(page.MessageFontFamily, Default.MessageFontFamily),
                ParseFontSize(page.MessageFontSize, Default.MessageFontSize),
                page.ShowLineColorWhenMinimized,
                ParseTooltipLineCount(page.TooltipLineCount, Default.TooltipLineCount));
        }

        private static byte ParseAlpha(int value, byte fallback)
        {
            if (value < 0 || value > 255)
            {
                return fallback;
            }

            return (byte)value;
        }

        private static double ParseLineOutlineThickness(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return fallback;
            }

            if (value < 0.5 || value > 12.0)
            {
                return fallback;
            }

            return value;
        }

        private static string NormalizeFontFamily(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            return value.Trim();
        }

        private static double ParseFontSize(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return fallback;
            }

            if (value < 6.0 || value > 72.0)
            {
                return fallback;
            }

            return value;
        }

        private static int ParseTooltipLineCount(int value, int fallback)
        {
            if (value < 1 || value > 50)
            {
                return fallback;
            }

            return value;
        }

        private static Color ParseColor(string value, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            string trimmed = value.Trim();
            try
            {
                if (trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    object converted = ColorConverter.ConvertFromString(trimmed);
                    if (converted is Color parsed)
                    {
                        return parsed;
                    }
                }

                string[] segments = trimmed.Split(',');
                if (segments.Length == 3 || segments.Length == 4)
                {
                    int startIndex = 0;
                    byte alpha = 0xFF;

                    if (segments.Length == 4)
                    {
                        if (!byte.TryParse(segments[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out alpha))
                        {
                            return fallback;
                        }

                        startIndex = 1;
                    }

                    if (!byte.TryParse(segments[startIndex].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte red) ||
                        !byte.TryParse(segments[startIndex + 1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte green) ||
                        !byte.TryParse(segments[startIndex + 2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte blue))
                    {
                        return fallback;
                    }

                    return Color.FromArgb(alpha, red, green, blue);
                }
            }
            catch
            {
                return fallback;
            }

            return fallback;
        }
    }
}
