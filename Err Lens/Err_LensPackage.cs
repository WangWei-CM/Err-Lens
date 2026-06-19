using Microsoft.VisualStudio.Shell;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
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

        public static event EventHandler OptionsChanged;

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

            lock (Gate)
            {
                _current = palette;
                unchecked
                {
                    _version++;
                }
            }

            OptionsChanged?.Invoke(null, EventArgs.Empty);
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
            11d);

        // Inputs: validated color, visibility, layout, and font settings from the options page.
        // Processing: stores values in immutable properties so editor rendering can read a stable snapshot.
        // Return behavior: constructors do not return a value; the initialized palette instance is the result.
        public ErrLensColorPalette(
            Color errorColor,
            Color warningColor,
            Color hintColor,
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
            double messageFontSize)
        {
            ErrorColor = errorColor;
            WarningColor = warningColor;
            HintColor = hintColor;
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
        }

        public Color ErrorColor { get; }

        public Color WarningColor { get; }

        public Color HintColor { get; }

        public Color MessageTextColor { get; } = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);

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

        public static ErrLensColorPalette From(ErrLensOptionsPage page)
        {
            return new ErrLensColorPalette(
                ParseColor(page.ErrorColor, Default.ErrorColor),
                ParseColor(page.WarningColor, Default.WarningColor),
                ParseColor(page.HintColor, Default.HintColor),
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
                ParseFontSize(page.MessageFontSize, Default.MessageFontSize));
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
