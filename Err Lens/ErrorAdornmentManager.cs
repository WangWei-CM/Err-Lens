using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace Err_Lens
{
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class ErrorAdornmentManager : IWpfTextViewCreationListener
    {
        [Import]
        internal IViewTagAggregatorFactoryService TagAggregatorFactory = null;

        public void TextViewCreated(IWpfTextView textView)
        {
            ErrLensViewState viewState = textView.Properties.GetOrCreateSingletonProperty(() => new ErrLensViewState());

            textView.Properties.GetOrCreateSingletonProperty(
                () => new ErrorAdornmentController(textView, TagAggregatorFactory.CreateTagAggregator<IErrorTag>(textView), viewState));
        }
    }

    [Export(typeof(ILineTransformSourceProvider))]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class ErrLensLineTransformSourceProvider : ILineTransformSourceProvider
    {
        public ILineTransformSource Create(IWpfTextView textView)
        {
            ErrLensViewState viewState = textView.Properties.GetOrCreateSingletonProperty(() => new ErrLensViewState());
            return textView.Properties.GetOrCreateSingletonProperty(() => new ErrLensLineTransformSource(textView, viewState));
        }
    }

    internal sealed class ErrorAdornmentController : IDisposable
    {
        private const double MessageHorizontalPadding = 6.0;
        private const double InlineOverlapGap = 8.0;

        private readonly IWpfTextView _view;
        private readonly ITagAggregator<IErrorTag> _errorTagAggregator;
        private readonly IAdornmentLayer _lineLayer;
        private readonly IAdornmentLayer _messageLayer;
        private readonly ErrLensViewState _viewState;
        private readonly Dictionary<int, bool> _lineOverlapCache = new Dictionary<int, bool>();

        private bool _isClosed;
        private bool _redrawPending;
        private int _paletteVersion = -1;
        private RenderPalette _palette;
        private int _lineOverlapCacheLineCount = -1;
        private double _lineOverlapCacheViewportLeft = double.NaN;
        private double _lineOverlapCacheViewportWidth = double.NaN;
        private double _lineOverlapCacheZoomLevel = double.NaN;

        public ErrorAdornmentController(IWpfTextView view, ITagAggregator<IErrorTag> errorTagAggregator, ErrLensViewState viewState)
        {
            _view = view;
            _errorTagAggregator = errorTagAggregator;
            _viewState = viewState;
            _lineLayer = _view.GetAdornmentLayer(ErrLensAdornmentLayers.ErrorLineLayer);
            _messageLayer = _view.GetAdornmentLayer(ErrLensAdornmentLayers.ErrorMessageLayer);

            _view.LayoutChanged += OnLayoutChanged;
            _view.Closed += OnViewClosed;
            _errorTagAggregator.TagsChanged += OnTagsChanged;
            ErrLensRuntimeOptions.OptionsChanged += OnOptionsChanged;

            QueueRedraw();
        }

        public void Dispose()
        {
            if (_isClosed)
            {
                return;
            }

            _isClosed = true;
            _view.LayoutChanged -= OnLayoutChanged;
            _view.Closed -= OnViewClosed;
            _errorTagAggregator.TagsChanged -= OnTagsChanged;
            ErrLensRuntimeOptions.OptionsChanged -= OnOptionsChanged;
            _errorTagAggregator.Dispose();
        }

        private void OnViewClosed(object sender, EventArgs e)
        {
            Dispose();
        }

        private void OnLayoutChanged(object sender, TextViewLayoutChangedEventArgs e)
        {
            if (e.HorizontalTranslation)
            {
                InvalidateLineOverlapCache();
            }
            else if (e.NewOrReformattedLines.Count > 0 && !e.VerticalTranslation)
            {
                InvalidateLineOverlapCacheForLines(e.NewOrReformattedLines);
            }

            if (e.NewOrReformattedLines.Count > 0 || e.VerticalTranslation || e.HorizontalTranslation)
            {
                QueueRedraw();
            }
        }

        private void OnTagsChanged(object sender, TagsChangedEventArgs e)
        {
            InvalidateLineOverlapCache();
            QueueRedraw();
        }

        private void OnOptionsChanged(object sender, EventArgs e)
        {
            _paletteVersion = -1;
            InvalidateLineOverlapCache();
            QueueRedraw();
        }

        private void QueueRedraw()
        {
            if (_isClosed || _redrawPending)
            {
                return;
            }

            _redrawPending = true;
#pragma warning disable VSTHRD001, VSTHRD110
            _view.VisualElement.Dispatcher.BeginInvoke(new Action(() =>
            {
                _redrawPending = false;

                if (_isClosed)
                {
                    return;
                }

                RedrawVisibleDiagnostics();
            }), DispatcherPriority.Background);
#pragma warning restore VSTHRD001, VSTHRD110
        }

        private void RedrawVisibleDiagnostics()
        {
            _lineLayer.RemoveAllAdornments();
            _messageLayer.RemoveAllAdornments();

            ITextViewLineCollection viewLines = _view.TextViewLines;
            if (viewLines == null || viewLines.Count == 0)
            {
                return;
            }

            ITextSnapshot snapshot = _view.TextSnapshot;
            if (snapshot.Length == 0)
            {
                _viewState.UpdateMessageRowLines(snapshot, new HashSet<int>());
                return;
            }

            ITextViewLine firstVisibleLine = viewLines.FirstVisibleLine;
            ITextViewLine lastVisibleLine = viewLines.LastVisibleLine;
            if (firstVisibleLine == null || lastVisibleLine == null)
            {
                return;
            }

            SnapshotSpan visibleSpan = new SnapshotSpan(firstVisibleLine.Start, lastVisibleLine.End);
            var visibleSpans = new NormalizedSnapshotSpanCollection(visibleSpan);
            ErrLensColorPalette options = ErrLensRuntimeOptions.Current;

            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine = CollectLineDiagnostics(snapshot, visibleSpans, options);
            if (diagnosticsByLine.Count == 0)
            {
                _viewState.UpdateMessageRowLines(snapshot, new HashSet<int>());
                return;
            }

            EnsurePalette(options);
            EnsureLineOverlapCacheContext(snapshot.LineCount);

            var linesNeedingExtraRow = new HashSet<int>();
            Dictionary<int, BadgeLayout> badgeLayouts = BuildBadgeLayouts(viewLines, diagnosticsByLine, linesNeedingExtraRow);

            if (_viewState.UpdateMessageRowLines(snapshot, linesNeedingExtraRow))
            {
                // Trigger re-layout without repositioning the viewport.
                _view.VisualElement.InvalidateMeasure();
                _view.VisualElement.InvalidateArrange();
                QueueRedraw();
                return;
            }

            foreach (ITextViewLine line in viewLines)
            {
                int lineNumber = line.Start.GetContainingLine().LineNumber;
                if (!diagnosticsByLine.TryGetValue(lineNumber, out LineDiagnosticInfo info))
                {
                    continue;
                }

                DrawLineBackground(line, info);

                if (!line.IsLastTextViewLineForSnapshotLine)
                {
                    continue;
                }

                if (badgeLayouts.TryGetValue(lineNumber, out BadgeLayout badgeLayout))
                {
                    bool renderBelow = _viewState.ShouldRenderMessageBelow(snapshot, lineNumber);
                    DrawMessageBadge(line, info, badgeLayout, renderBelow);
                }
            }
        }

        private Dictionary<int, BadgeLayout> BuildBadgeLayouts(
            ITextViewLineCollection viewLines,
            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine,
            HashSet<int> linesNeedingExtraRow)
        {
            var layouts = new Dictionary<int, BadgeLayout>();

            foreach (ITextViewLine line in viewLines)
            {
                if (!line.IsLastTextViewLineForSnapshotLine)
                {
                    continue;
                }

                int lineNumber = line.Start.GetContainingLine().LineNumber;
                if (!diagnosticsByLine.TryGetValue(lineNumber, out LineDiagnosticInfo info))
                {
                    continue;
                }

                string badgeText = info.GetBadgeText();
                if (string.IsNullOrEmpty(badgeText))
                {
                    continue;
                }

                Size badgeSize = MeasureBadge(badgeText);
                if (GetOrComputeLineOverlap(line, lineNumber, badgeSize.Width))
                {
                    linesNeedingExtraRow.Add(lineNumber);
                }

                layouts[lineNumber] = new BadgeLayout(badgeText, badgeSize);
            }

            return layouts;
        }

        private bool GetOrComputeLineOverlap(ITextViewLine line, int lineNumber, double badgeWidth)
        {
            if (_lineOverlapCache.TryGetValue(lineNumber, out bool overlaps))
            {
                return overlaps;
            }

            double inlineLeft = GetInlineBadgeLeft(badgeWidth);
            double textRight = GetLineTextRight(line);
            overlaps = inlineLeft < textRight + InlineOverlapGap;
            _lineOverlapCache[lineNumber] = overlaps;

            return overlaps;
        }

        private Dictionary<int, LineDiagnosticInfo> CollectLineDiagnostics(
            ITextSnapshot snapshot,
            NormalizedSnapshotSpanCollection visibleSpans,
            ErrLensColorPalette options)
        {
            var diagnosticsByLine = new Dictionary<int, LineDiagnosticInfo>();

            foreach (IMappingTagSpan<IErrorTag> mappingTag in _errorTagAggregator.GetTags(visibleSpans))
            {
                IErrorTag errorTag = mappingTag.Tag;
                if (errorTag == null)
                {
                    continue;
                }

                NormalizedSnapshotSpanCollection mappedSpans = mappingTag.Span.GetSpans(snapshot);
                if (mappedSpans.Count == 0)
                {
                    continue;
                }

                ErrorSeverity severity = GetSeverity(errorTag.ErrorType);
                if (!ShouldRenderSeverity(severity, options))
                {
                    continue;
                }

                string message = ExtractMessage(errorTag.ToolTipContent);

                foreach (SnapshotSpan mappedSpan in mappedSpans)
                {
                    AddSpanLines(diagnosticsByLine, mappedSpan, severity, message);
                }
            }

            return diagnosticsByLine;
        }

        private static void AddSpanLines(Dictionary<int, LineDiagnosticInfo> diagnosticsByLine, SnapshotSpan mappedSpan, ErrorSeverity severity, string message)
        {
            if (mappedSpan.Snapshot.Length == 0)
            {
                return;
            }

            int startLine = mappedSpan.Start.GetContainingLine().LineNumber;
            int endLine;

            if (mappedSpan.Length == 0)
            {
                endLine = startLine;
            }
            else
            {
                int lastPosition = Math.Min(mappedSpan.End.Position - 1, mappedSpan.Snapshot.Length - 1);
                endLine = mappedSpan.Snapshot.GetLineFromPosition(lastPosition).LineNumber;
            }

            for (int lineNumber = startLine; lineNumber <= endLine; lineNumber++)
            {
                if (!diagnosticsByLine.TryGetValue(lineNumber, out LineDiagnosticInfo info))
                {
                    info = new LineDiagnosticInfo();
                    diagnosticsByLine[lineNumber] = info;
                }

                info.AddDiagnostic(severity, message);
            }
        }

        private void EnsurePalette(ErrLensColorPalette options)
        {
            int currentVersion = ErrLensRuntimeOptions.Version;
            if (_palette != null && currentVersion == _paletteVersion)
            {
                return;
            }

            _palette = RenderPalette.From(options);
            _paletteVersion = currentVersion;
        }

        private void EnsureLineOverlapCacheContext(int lineCount)
        {
            if (_lineOverlapCacheLineCount == lineCount &&
                AreClose(_lineOverlapCacheViewportLeft, _view.ViewportLeft) &&
                AreClose(_lineOverlapCacheViewportWidth, _view.ViewportWidth) &&
                AreClose(_lineOverlapCacheZoomLevel, _view.ZoomLevel))
            {
                return;
            }

            _lineOverlapCache.Clear();
            _lineOverlapCacheLineCount = lineCount;
            _lineOverlapCacheViewportLeft = _view.ViewportLeft;
            _lineOverlapCacheViewportWidth = _view.ViewportWidth;
            _lineOverlapCacheZoomLevel = _view.ZoomLevel;
        }

        private void InvalidateLineOverlapCacheForLines(IEnumerable<ITextViewLine> lines)
        {
            if (lines == null || _lineOverlapCache.Count == 0)
            {
                return;
            }

            foreach (ITextViewLine line in lines)
            {
                if (line == null || !line.IsLastTextViewLineForSnapshotLine)
                {
                    continue;
                }

                int lineNumber = line.Start.GetContainingLine().LineNumber;
                _lineOverlapCache.Remove(lineNumber);
            }
        }

        private void InvalidateLineOverlapCache()
        {
            _lineOverlapCache.Clear();
            _lineOverlapCacheLineCount = -1;
            _lineOverlapCacheViewportLeft = double.NaN;
            _lineOverlapCacheViewportWidth = double.NaN;
            _lineOverlapCacheZoomLevel = double.NaN;
        }

        private static bool AreClose(double left, double right)
        {
            return Math.Abs(left - right) < 0.1;
        }

        private void DrawLineBackground(ITextViewLine line, LineDiagnosticInfo info)
        {
            var rect = new Border
            {
                Width = Math.Max(1.0, _view.ViewportWidth),
                Height = Math.Max(1.0, line.Height),
                Background = GetLineBrush(info.HighestSeverity),
                IsHitTestVisible = false
            };

            Canvas.SetLeft(rect, _view.ViewportLeft);
            Canvas.SetTop(rect, line.Top);

            _lineLayer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, rect, rect, null);
        }

        private void DrawMessageBadge(ITextViewLine line, LineDiagnosticInfo info, BadgeLayout layout, bool renderBelow)
        {
            var textBlock = new TextBlock
            {
                Text = layout.Text,
                Foreground = _palette.MessageForegroundBrush,
                FontSize = 11,
                Margin = new Thickness(6, 1, 6, 1),
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var badge = new Border
            {
                Child = textBlock,
                Background = GetMessageBrush(info.MessageSeverity),
                CornerRadius = new CornerRadius(3),
                IsHitTestVisible = false
            };

            double x = GetInlineBadgeLeft(layout.Size.Width);
            double y;

            if (renderBelow)
            {
                // line.Bottom already includes the extra row from line transform.
                // Keep the badge inside that row instead of placing it below the line box.
                double messageRowTop = line.Bottom - ErrLensViewState.MessageRowHeight;
                y = messageRowTop + Math.Max(0.0, (ErrLensViewState.MessageRowHeight - layout.Size.Height) / 2.0);
            }
            else
            {
                y = line.Top + Math.Max(0.0, (line.Height - layout.Size.Height) / 2.0);
            }

            Canvas.SetLeft(badge, x);
            Canvas.SetTop(badge, y);

            _messageLayer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, badge, badge, null);
        }

        private double GetInlineBadgeLeft(double badgeWidth)
        {
            return _view.ViewportLeft + Math.Max(MessageHorizontalPadding, _view.ViewportWidth - badgeWidth - MessageHorizontalPadding);
        }

        private static double GetLineTextRight(ITextViewLine line)
        {
            SnapshotSpan lineSpan = line.Extent;
            if (lineSpan.Length == 0)
            {
                return line.Left;
            }

            double right = line.Left;
            foreach (TextBounds bounds in line.GetNormalizedTextBounds(lineSpan))
            {
                if (bounds.Right > right)
                {
                    right = bounds.Right;
                }
            }

            return right;
        }

        private static Size MeasureBadge(string text)
        {
            var textBlock = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Margin = new Thickness(6, 1, 6, 1),
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var badge = new Border
            {
                Child = textBlock,
                CornerRadius = new CornerRadius(3)
            };

            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return badge.DesiredSize;
        }

        private Brush GetLineBrush(ErrorSeverity severity)
        {
            switch (severity)
            {
                case ErrorSeverity.Warning:
                    return _palette.WarningLineBrush;
                case ErrorSeverity.Hint:
                    return _palette.HintLineBrush;
                default:
                    return _palette.ErrorLineBrush;
            }
        }

        private Brush GetMessageBrush(ErrorSeverity severity)
        {
            switch (severity)
            {
                case ErrorSeverity.Warning:
                    return _palette.WarningMessageBrush;
                case ErrorSeverity.Hint:
                    return _palette.HintMessageBrush;
                default:
                    return _palette.ErrorMessageBrush;
            }
        }

        private static ErrorSeverity GetSeverity(string errorType)
        {
            if (IsHintType(errorType))
            {
                return ErrorSeverity.Hint;
            }

            if (IsWarningType(errorType))
            {
                return ErrorSeverity.Warning;
            }

            return ErrorSeverity.Error;
        }

        private static bool IsWarningType(string errorType)
        {
            if (string.IsNullOrEmpty(errorType))
            {
                return false;
            }

            return string.Equals(errorType, PredefinedErrorTypeNames.Warning, StringComparison.OrdinalIgnoreCase) ||
                errorType.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsHintType(string errorType)
        {
            if (string.IsNullOrEmpty(errorType))
            {
                return false;
            }

            return errorType.IndexOf("suggestion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                errorType.IndexOf("hint", StringComparison.OrdinalIgnoreCase) >= 0 ||
                errorType.IndexOf("info", StringComparison.OrdinalIgnoreCase) >= 0 ||
                errorType.IndexOf("hidden", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ShouldRenderSeverity(ErrorSeverity severity, ErrLensColorPalette options)
        {
            switch (severity)
            {
                case ErrorSeverity.Warning:
                    return options == null || options.ShowWarnings;
                case ErrorSeverity.Hint:
                    return options == null || options.ShowHints;
                default:
                    return true;
            }
        }

        private static string ExtractMessage(object tooltipContent)
        {
            if (tooltipContent == null)
            {
                return string.Empty;
            }

            if (tooltipContent is string message)
            {
                return NormalizeMessage(message);
            }

            if (tooltipContent is IEnumerable collection)
            {
                foreach (object item in collection)
                {
                    if (item == null)
                    {
                        continue;
                    }

                    string text = NormalizeMessage(item.ToString());
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
            }

            return NormalizeMessage(tooltipContent.ToString());
        }

        private static string NormalizeMessage(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string normalized = value.Replace("\r", " ").Replace("\n", " ").Trim();
            if (normalized.Length > 96)
            {
                normalized = normalized.Substring(0, 96) + "...";
            }

            return normalized;
        }

        private static Brush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Color Darken(Color color, double factor)
        {
            return Color.FromArgb(
                color.A,
                (byte)Math.Max(0, Math.Min(255, (int)Math.Round(color.R * factor))),
                (byte)Math.Max(0, Math.Min(255, (int)Math.Round(color.G * factor))),
                (byte)Math.Max(0, Math.Min(255, (int)Math.Round(color.B * factor))));
        }

        private static Brush CreateLineGradientBrush(Color baseColor)
        {
            byte rightAlpha = (byte)Math.Max(90, Math.Min(170, (int)Math.Round(baseColor.A * 0.55)));
            byte leftAlpha = (byte)Math.Max(16, rightAlpha / 5);

            var left = Color.FromArgb(leftAlpha, baseColor.R, baseColor.G, baseColor.B);
            var right = Color.FromArgb(rightAlpha, baseColor.R, baseColor.G, baseColor.B);

            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0.0, 0.5),
                EndPoint = new Point(1.0, 0.5)
            };

            brush.GradientStops.Add(new GradientStop(left, 0.0));
            brush.GradientStops.Add(new GradientStop(right, 1.0));
            brush.Freeze();

            return brush;
        }

        private sealed class RenderPalette
        {
            private RenderPalette(
                Brush errorLineBrush,
                Brush warningLineBrush,
                Brush hintLineBrush,
                Brush errorMessageBrush,
                Brush warningMessageBrush,
                Brush hintMessageBrush,
                Brush messageForegroundBrush)
            {
                ErrorLineBrush = errorLineBrush;
                WarningLineBrush = warningLineBrush;
                HintLineBrush = hintLineBrush;
                ErrorMessageBrush = errorMessageBrush;
                WarningMessageBrush = warningMessageBrush;
                HintMessageBrush = hintMessageBrush;
                MessageForegroundBrush = messageForegroundBrush;
            }

            public Brush ErrorLineBrush { get; }

            public Brush WarningLineBrush { get; }

            public Brush HintLineBrush { get; }

            public Brush ErrorMessageBrush { get; }

            public Brush WarningMessageBrush { get; }

            public Brush HintMessageBrush { get; }

            public Brush MessageForegroundBrush { get; }

            public static RenderPalette From(ErrLensColorPalette colors)
            {
                Color errorBadgeColor = colors.ErrorColor;
                errorBadgeColor.A = 0xFF;

                Color warningBadgeColor = colors.WarningColor;
                warningBadgeColor.A = 0xFF;

                Color hintBadgeColor = colors.HintColor;
                hintBadgeColor.A = 0xFF;

                return new RenderPalette(
                    CreateLineGradientBrush(colors.ErrorColor),
                    CreateLineGradientBrush(colors.WarningColor),
                    CreateLineGradientBrush(colors.HintColor),
                    CreateFrozenBrush(errorBadgeColor),
                    CreateFrozenBrush(warningBadgeColor),
                    CreateFrozenBrush(hintBadgeColor),
                    CreateFrozenBrush(colors.MessageTextColor));
            }
        }

        private sealed class BadgeLayout
        {
            public BadgeLayout(string text, Size size)
            {
                Text = text;
                Size = size;
            }

            public string Text { get; }

            public Size Size { get; }
        }

        private sealed class LineDiagnosticInfo
        {
            private const int MaxTrackedMessages = 8;

            public ErrorSeverity HighestSeverity { get; private set; } = ErrorSeverity.Hint;

            public ErrorSeverity MessageSeverity { get; private set; } = ErrorSeverity.Hint;

            public int MessageCount { get; private set; }

            public string FirstMessage { get; private set; }

            public void AddDiagnostic(ErrorSeverity severity, string message)
            {
                if (severity > HighestSeverity)
                {
                    HighestSeverity = severity;
                }

                if (MessageCount == 0)
                {
                    MessageSeverity = severity;
                }

                if (string.IsNullOrWhiteSpace(message) || MessageCount >= MaxTrackedMessages)
                {
                    return;
                }

                if (MessageCount == 0)
                {
                    FirstMessage = message;
                    MessageSeverity = severity;
                }

                MessageCount++;
            }

            public string GetBadgeText()
            {
                if (string.IsNullOrWhiteSpace(FirstMessage))
                {
                    switch (MessageSeverity)
                    {
                        case ErrorSeverity.Warning:
                            return "warning";
                        case ErrorSeverity.Hint:
                            return "hint";
                        default:
                            return "error";
                    }
                }

                if (MessageCount <= 1)
                {
                    return FirstMessage;
                }

                return FirstMessage + " (+" + (MessageCount - 1) + ")";
            }
        }

        private enum ErrorSeverity
        {
            Hint = 0,
            Warning = 1,
            Error = 2
        }
    }

    internal sealed class ErrLensLineTransformSource : ILineTransformSource, IDisposable
    {
        private static readonly LineTransform DefaultTransform = new LineTransform(0.0, 0.0, 1.0);
        private static readonly LineTransform ExpandedTransform = new LineTransform(0.0, ErrLensViewState.MessageRowHeight, 1.0);

        private readonly IWpfTextView _view;
        private readonly ErrLensViewState _viewState;

        public ErrLensLineTransformSource(IWpfTextView view, ErrLensViewState viewState)
        {
            _view = view;
            _viewState = viewState;

            _view.Closed += OnViewClosed;
        }

        public LineTransform GetLineTransform(ITextViewLine line, double yPosition, ViewRelativePosition placement)
        {
            if (!line.IsLastTextViewLineForSnapshotLine)
            {
                return DefaultTransform;
            }

            int lineNumber = line.Start.GetContainingLine().LineNumber;
            if (_viewState.ShouldRenderMessageBelow(line.Start.Snapshot, lineNumber))
            {
                return ExpandedTransform;
            }

            return DefaultTransform;
        }

        public void Dispose()
        {
            _view.Closed -= OnViewClosed;
        }

        private void OnViewClosed(object sender, EventArgs e)
        {
            Dispose();
        }
    }

    internal sealed class ErrLensViewState
    {
        public const double MessageRowHeight = 20.0;

        private readonly object _gate = new object();

        private HashSet<int> _linesWithExtraMessageRow = new HashSet<int>();

        public bool UpdateMessageRowLines(ITextSnapshot snapshot, HashSet<int> linesWithExtraMessageRow)
        {
            if (snapshot == null)
            {
                return false;
            }

            bool changed;
            lock (_gate)
            {
                changed = !_linesWithExtraMessageRow.SetEquals(linesWithExtraMessageRow);
                if (!changed)
                {
                    return false;
                }

                _linesWithExtraMessageRow = new HashSet<int>(linesWithExtraMessageRow);
            }

            return true;
        }

        public bool ShouldRenderMessageBelow(ITextSnapshot snapshot, int lineNumber)
        {
            lock (_gate)
            {
                return _linesWithExtraMessageRow.Contains(lineNumber);
            }
        }
    }
}
