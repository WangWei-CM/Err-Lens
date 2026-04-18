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

    public sealed class ErrLensOptionsPage : DialogPage
    {
        [Category("Colors")]
        [DisplayName("Error Highlight Color")]
        [Description("Background highlight color for errors. Use #RRGGBB, #AARRGGBB, or A,R,G,B.")]
        [DefaultValue("#FF0000")]
        public string ErrorColor { get; set; } = "#FF0000";

        [Category("Colors")]
        [DisplayName("Warning Highlight Color")]
        [Description("Background highlight color for warnings. Use #RRGGBB, #AARRGGBB, or A,R,G,B.")]
        [DefaultValue("#FFFF00")]
        public string WarningColor { get; set; } = "#FFFF00";

        [Category("Colors")]
        [DisplayName("Hint Highlight Color")]
        [Description("Background highlight color for hints/suggestions. Use #RRGGBB, #AARRGGBB, or A,R,G,B.")]
        [DefaultValue("#0000FF")]
        public string HintColor { get; set; } = "#0000FF";

        [Category("Visibility")]
        [DisplayName("Show Warnings")]
        [Description("Show warning highlights and messages.")]
        [DefaultValue(true)]
        public bool ShowWarnings { get; set; } = true;

        [Category("Visibility")]
        [DisplayName("Show Hints")]
        [Description("Show hint/suggestion highlights and messages.")]
        [DefaultValue(true)]
        public bool ShowHints { get; set; } = true;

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
        public static readonly ErrLensColorPalette Default = new ErrLensColorPalette(
            Color.FromArgb(0xFF, 0xFF, 0x00, 0x00),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0x00),
            Color.FromArgb(0xFF, 0x00, 0x00, 0xFF),
            true,
            true);

        public ErrLensColorPalette(Color errorColor, Color warningColor, Color hintColor, bool showWarnings, bool showHints)
        {
            ErrorColor = errorColor;
            WarningColor = warningColor;
            HintColor = hintColor;
            ShowWarnings = showWarnings;
            ShowHints = showHints;
        }

        public Color ErrorColor { get; }

        public Color WarningColor { get; }

        public Color HintColor { get; }

        public Color MessageTextColor { get; } = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);

        public bool ShowWarnings { get; }

        public bool ShowHints { get; }

        public static ErrLensColorPalette From(ErrLensOptionsPage page)
        {
            return new ErrLensColorPalette(
                ParseColor(page.ErrorColor, Default.ErrorColor),
                ParseColor(page.WarningColor, Default.WarningColor),
                ParseColor(page.HintColor, Default.HintColor),
                page.ShowWarnings,
                page.ShowHints);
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
