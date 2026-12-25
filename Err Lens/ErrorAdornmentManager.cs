using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.TableControl;
using Microsoft.VisualStudio.Shell.TableManager;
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

        [Import(AllowDefault = true)]
        internal ITableManagerProvider TableManagerProvider = null;

        public void TextViewCreated(IWpfTextView textView)
        {
            ErrLensViewState viewState = textView.Properties.GetOrCreateSingletonProperty(() => new ErrLensViewState());

            try
            {
                textView.Properties.GetOrCreateSingletonProperty(
                    () => new ErrorAdornmentController(textView, TagAggregatorFactory.CreateTagAggregator<IErrorTag>(textView), viewState, TableManagerProvider));
            }
            catch
            {
                // Inputs: the optional Error List integration can fail on VS installations where the table
                // manager export is unavailable or still loading.
                // Processing: retry with a null table manager so the original editor IErrorTag path still
                // creates adornments for IntelliSense diagnostics.
                // Return behavior: no value is returned; failure of the optional path must not disable Err Lens.
                textView.Properties.GetOrCreateSingletonProperty(
                    () => new ErrorAdornmentController(textView, TagAggregatorFactory.CreateTagAggregator<IErrorTag>(textView), viewState, null));
            }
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
        private const double MessageVerticalPadding = 0.5;
        private const double MessageRowSpacing = 0.0;
        private const double InlineOverlapGap = 8.0;
        private const double MessageCornerRadius = 3.0;
        private const double ExpandGlyphSize = 8.0;
        private const double ExpandGlyphHorizontalMargin = 4.0;
        private const double MinimumBadgeWidth = 120.0;
        // Extra horizontal room added to the measured badge width. Guards against the sub-pixel gap
        // between off-tree measurement and on-tree (pixel-snapped) rendering that would otherwise clip
        // the last character with non-default fonts/sizes.
        private const double BadgeTextWidthSlack = 2.0;
        private const double IndicatorDotSize = 9.0;
        private const double IndicatorDotRightMargin = 6.0;
        private const string DefaultMessageFontFamilyName = "Consolas";
        private const double DefaultMessageFontSize = 11.0;
        private const int DetailSearchMessageMaxLength = 180;
        private const string LearnSearchUriPrefix = "https://learn.microsoft.com/search/?terms=";
        private static readonly bool EnableErrorListDiagnostics = true;
        private static readonly Brush IndicatorDotStrokeBrush = CreateIndicatorDotStrokeBrush();
        private const int ErrorListRefreshIntervalMilliseconds = 1500;
        private const int MaxErrorListItemsPerRefresh = 5000;
        private const string ActivityLogSource = "Err Lens";
        private const string EmptyRenderSignature = "<empty>";

        private readonly IWpfTextView _view;
        private readonly ITagAggregator<IErrorTag> _errorTagAggregator;
        private readonly IAdornmentLayer _lineLayer;
        private readonly IAdornmentLayer _messageLayer;
        private readonly ErrLensViewState _viewState;
        private readonly ITableManagerProvider _tableManagerProvider;
        private readonly ErrorTableDataSink _errorTableSink;
        private readonly object _errorTableGate = new object();
        private readonly Dictionary<ITableDataSource, IDisposable> _errorTableSubscriptions = new Dictionary<ITableDataSource, IDisposable>();
        private readonly Dictionary<int, LineOverlapCacheEntry> _lineOverlapCache = new Dictionary<int, LineOverlapCacheEntry>();
        private readonly DispatcherTimer _errorListRefreshTimer;
        private ITableManager _errorTableManager;
        private bool _errorTableSourcesEventSubscribed;

        private bool _isClosed;
        private bool _redrawPending;
        private bool _loggedErrorTableSubscriptionState;
        private int _paletteVersion = -1;
        private RenderPalette _palette;
        private string _lastRenderSignature;
        private System.Windows.Controls.Primitives.Popup _detailPopup;
        private int _lineOverlapCacheLineCount = -1;
        private double _lineOverlapCacheViewportLeft = double.NaN;
        private double _lineOverlapCacheViewportWidth = double.NaN;
        private double _lineOverlapCacheZoomLevel = double.NaN;

        public ErrorAdornmentController(IWpfTextView view, ITagAggregator<IErrorTag> errorTagAggregator, ErrLensViewState viewState, ITableManagerProvider tableManagerProvider)
        {
            _view = view;
            _errorTagAggregator = errorTagAggregator;
            _viewState = viewState;
            _tableManagerProvider = tableManagerProvider;
            _errorTableSink = new ErrorTableDataSink(this);
            _lineLayer = _view.GetAdornmentLayer(ErrLensAdornmentLayers.ErrorLineLayer);
            _messageLayer = _view.GetAdornmentLayer(ErrLensAdornmentLayers.ErrorMessageLayer);

            _view.LayoutChanged += OnLayoutChanged;
            _view.Closed += OnViewClosed;
            _errorTagAggregator.TagsChanged += OnTagsChanged;
            ErrLensRuntimeOptions.OptionsChanged += OnOptionsChanged;
            ErrLensRuntimeOptions.VisibilityChanged += OnVisibilityChanged;

            if (EnableErrorListDiagnostics)
            {
#pragma warning disable VSTHRD001, VSTHRD110
                _view.VisualElement.Dispatcher.BeginInvoke(new Action(SubscribeToErrorTableSources), DispatcherPriority.ApplicationIdle);
#pragma warning restore VSTHRD001, VSTHRD110
            }

            if (EnableErrorListDiagnostics)
            {
                _errorListRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, _view.VisualElement.Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(ErrorListRefreshIntervalMilliseconds)
                };
                _errorListRefreshTimer.Tick += OnErrorListRefreshTimerTick;
                _errorListRefreshTimer.Start();
            }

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
            ErrLensRuntimeOptions.VisibilityChanged -= OnVisibilityChanged;
            if (_errorListRefreshTimer != null)
            {
                _errorListRefreshTimer.Stop();
                _errorListRefreshTimer.Tick -= OnErrorListRefreshTimerTick;
            }
            UnsubscribeFromErrorTableSources();
            _errorTagAggregator.Dispose();

            if (_detailPopup != null)
            {
                _detailPopup.IsOpen = false;
                _detailPopup = null;
            }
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

        private void OnVisibilityChanged(object sender, EventArgs e)
        {
            // Inputs: the master show/hide toggle flipped by the configured hotkey.
            // Processing: a fresh toggle starts from a clean slate, so any per-line reveals made by
            // clicking indicator dots are discarded; then reuse the coalesced redraw path.
            // Return behavior: no value is returned.
            _viewState.ClearRevealedLines();
            QueueRedraw();
        }

        private void OnErrorListRefreshTimerTick(object sender, EventArgs e)
        {
            // Inputs: periodic UI-thread timer ticks while the editor view is alive.
            // Processing: build diagnostics usually update the Error List without raising editor
            // tag events, so poll lightly and reuse the normal redraw coalescing path.
            // Return behavior: no value is returned; visible adornments refresh asynchronously.
            SubscribeToErrorTableSources();
            QueueRedraw();
        }

        private void OnErrorTableSourcesChanged(object sender, EventArgs e)
        {
            // Inputs: Error List table manager source changes.
            // Processing: resubscribes to any newly added build/IntelliSense data sources and schedules a
            // redraw because new diagnostics may be available for the current document.
            // Return behavior: no value is returned.
            SubscribeToErrorTableSources();
            QueueRedraw();
        }

        private void OnErrorTableDataChanged()
        {
            // Inputs: notifications from the Error List table data sink.
            // Processing: marshal to the editor dispatcher when needed and use the normal coalesced redraw
            // path so bursty build diagnostics do not trigger one render per Error List row.
            // Return behavior: no value is returned.
            if (_isClosed)
            {
                return;
            }

            Dispatcher dispatcher = _view.VisualElement.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                QueueRedraw();
                return;
            }

#pragma warning disable VSTHRD001, VSTHRD110
            dispatcher.BeginInvoke(new Action(QueueRedraw), DispatcherPriority.Background);
#pragma warning restore VSTHRD001, VSTHRD110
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
            ITextViewLineCollection viewLines = _view.TextViewLines;
            if (viewLines == null || viewLines.Count == 0)
            {
                ClearAllAdornments();
                _lastRenderSignature = null;
                return;
            }

            ITextSnapshot snapshot = _view.TextSnapshot;
            if (snapshot.Length == 0)
            {
                ClearAllAdornments();
                _lastRenderSignature = null;
                _viewState.UpdateMessageLayouts(snapshot, new Dictionary<int, double>(), new HashSet<string>());
                return;
            }

            ITextViewLine firstVisibleLine = viewLines.FirstVisibleLine;
            ITextViewLine lastVisibleLine = viewLines.LastVisibleLine;
            if (firstVisibleLine == null || lastVisibleLine == null)
            {
                ClearAllAdornments();
                _lastRenderSignature = null;
                return;
            }

            SnapshotSpan visibleSpan = new SnapshotSpan(firstVisibleLine.Start, lastVisibleLine.End);
            var visibleSpans = new NormalizedSnapshotSpanCollection(visibleSpan);
            ErrLensColorPalette options = ErrLensRuntimeOptions.Current;

            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine = CollectLineDiagnostics(snapshot, visibleSpans, options);
            if (diagnosticsByLine.Count == 0)
            {
                if (!string.Equals(_lastRenderSignature, EmptyRenderSignature, StringComparison.Ordinal))
                {
                    ClearAllAdornments();
                    _lastRenderSignature = EmptyRenderSignature;
                }

                _viewState.UpdateMessageLayouts(snapshot, new Dictionary<int, double>(), new HashSet<string>());
                return;
            }

            EnsurePalette(options);
            EnsureLineOverlapCacheContext(snapshot.LineCount);

            // When the toggle hotkey has hidden messages, only lines the user explicitly revealed (by
            // clicking their indicator dot) render full badges; every other diagnostic line collapses to
            // a single severity-colored dot on the right edge.
            bool messagesVisible = ErrLensRuntimeOptions.MessagesVisible;
            Dictionary<int, LineDiagnosticInfo> shownByLine = messagesVisible
                ? diagnosticsByLine
                : FilterRevealedLines(diagnosticsByLine);

            var lineBottomSpaces = new Dictionary<int, double>();
            var expandableMessageKeys = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<int, LineBadgeLayout> badgeLayouts = BuildBadgeLayouts(viewLines, shownByLine, lineBottomSpaces, expandableMessageKeys);

            if (_viewState.UpdateMessageLayouts(snapshot, lineBottomSpaces, expandableMessageKeys))
            {
                // Trigger line transform refresh immediately so expand/collapse updates without scrolling.
                RequestImmediateLayoutRefresh();
                QueueRedraw();
                return;
            }

            // Skip the rebuild when the visible result is identical to what is already on screen. The Error
            // List poll redraws on a timer; without this guard it would tear down and recreate the badge or
            // dot under the cursor every cycle, making its hover tooltip flicker and sometimes vanish.
            string signature = BuildRenderSignature(viewLines, diagnosticsByLine, shownByLine, badgeLayouts, messagesVisible);
            if (string.Equals(signature, _lastRenderSignature, StringComparison.Ordinal))
            {
                return;
            }

            ClearAllAdornments();
            _lastRenderSignature = signature;

            foreach (ITextViewLine line in viewLines)
            {
                int lineNumber = line.Start.GetContainingLine().LineNumber;
                if (!diagnosticsByLine.TryGetValue(lineNumber, out LineDiagnosticInfo info))
                {
                    continue;
                }

                if (shownByLine.ContainsKey(lineNumber))
                {
                    DrawLineBackground(line, info, options);

                    if (!line.IsLastTextViewLineForSnapshotLine)
                    {
                        continue;
                    }

                    if (badgeLayouts.TryGetValue(lineNumber, out LineBadgeLayout badgeLayout))
                    {
                        bool renderBelow = _viewState.ShouldRenderMessageBelow(snapshot, lineNumber);
                        DrawMessageBadges(line, lineNumber, badgeLayout, renderBelow, options);
                    }

                    continue;
                }

                // Hidden line (dot mode). Optionally keep the line background highlight (following the
                // normal coloring rules) on every view line of this snapshot line.
                if (options != null && options.ShowLineColorWhenMinimized)
                {
                    DrawLineBackground(line, info, options);
                }

                // Draw a single severity-colored indicator dot on the last view line for this snapshot
                // line so wrapped lines still get exactly one dot.
                if (line.IsLastTextViewLineForSnapshotLine)
                {
                    DrawLineIndicatorDot(line, lineNumber, info);
                }
            }
        }

        private void ClearAllAdornments()
        {
            _lineLayer.RemoveAllAdornments();
            _messageLayer.RemoveAllAdornments();
        }

        // Inputs: the resolved render plan (geometry, diagnostics, shown/dot split, badge layouts, mode).
        // Processing: serializes everything that affects the drawn output into a compact string so two
        // identical renders compare equal and the redundant rebuild can be skipped.
        // Return behavior: a signature string for comparison against the previous render.
        private string BuildRenderSignature(
            ITextViewLineCollection viewLines,
            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine,
            Dictionary<int, LineDiagnosticInfo> shownByLine,
            Dictionary<int, LineBadgeLayout> badgeLayouts,
            bool messagesVisible)
        {
            var sb = new StringBuilder(256);
            sb.Append(ErrLensRuntimeOptions.Version).Append('|');
            sb.Append(messagesVisible ? '1' : '0').Append('|');
            sb.Append(Math.Round(_view.ViewportLeft, 1)).Append(',');
            sb.Append(Math.Round(_view.ViewportWidth, 1)).Append(',');
            sb.Append(Math.Round(_view.ViewportTop, 1)).Append(',');
            sb.Append(Math.Round(_view.ZoomLevel, 2)).Append(';');

            foreach (ITextViewLine line in viewLines)
            {
                int lineNumber = line.Start.GetContainingLine().LineNumber;
                if (!diagnosticsByLine.TryGetValue(lineNumber, out LineDiagnosticInfo info))
                {
                    continue;
                }

                sb.Append(lineNumber).Append(':');
                sb.Append(Math.Round(line.Top, 1)).Append(',');
                sb.Append(Math.Round(line.Height, 1)).Append(',');
                sb.Append(line.IsLastTextViewLineForSnapshotLine ? 'L' : '_');

                if (shownByLine.ContainsKey(lineNumber) && badgeLayouts.TryGetValue(lineNumber, out LineBadgeLayout layout))
                {
                    sb.Append("S").Append(layout.RenderBelow ? 'b' : 'i');
                    foreach (BadgeLayout row in layout.Rows)
                    {
                        sb.Append('#').Append((int)row.Severity)
                          .Append(row.IsExpanded ? 'e' : 'c')
                          .Append(Math.Round(row.RowHeight, 1)).Append('~').Append(row.Text);
                    }
                }
                else
                {
                    // Dot mode: the dot color and its hover tooltip both depend on severity + messages.
                    sb.Append('D').Append((int)info.HighestSeverity);
                    foreach (DiagnosticEntry diagnostic in info.Diagnostics)
                    {
                        sb.Append('#').Append((int)diagnostic.Severity).Append('~').Append(diagnostic.Message);
                    }
                }

                sb.Append(';');
            }

            return sb.ToString();
        }

        // Inputs: every diagnostic line currently in view.
        // Processing: keeps only the lines the user revealed by clicking their indicator dot.
        // Return behavior: a new map limited to revealed lines (empty when none are revealed).
        private Dictionary<int, LineDiagnosticInfo> FilterRevealedLines(Dictionary<int, LineDiagnosticInfo> diagnosticsByLine)
        {
            var revealed = new Dictionary<int, LineDiagnosticInfo>();
            foreach (KeyValuePair<int, LineDiagnosticInfo> pair in diagnosticsByLine)
            {
                if (_viewState.IsLineRevealed(pair.Key))
                {
                    revealed.Add(pair.Key, pair.Value);
                }
            }

            return revealed;
        }

        // Inputs: a view line that has diagnostics while messages are globally hidden.
        // Processing: draws a small severity-colored circle on the right edge with a tooltip listing every
        // message on the line; clicking it reveals that line's full messages.
        // Return behavior: no value is returned; the dot is added to the message adornment layer.
        private void DrawLineIndicatorDot(ITextViewLine line, int lineNumber, LineDiagnosticInfo info)
        {
            var dot = new Ellipse
            {
                Width = IndicatorDotSize,
                Height = IndicatorDotSize,
                Fill = GetMessageBrush(info.HighestSeverity),
                Stroke = IndicatorDotStrokeBrush,
                StrokeThickness = 1.0,
                Cursor = Cursors.Hand,
                IsHitTestVisible = true,
                ToolTip = BuildIndicatorTooltip(info)
            };

            ToolTipService.SetInitialShowDelay(dot, 150);
            ToolTipService.SetShowDuration(dot, 60000);
            ToolTipService.SetBetweenShowDelay(dot, 0);

            dot.MouseLeftButtonDown += (sender, e) =>
            {
                // Mark handled so the click reveals the line instead of moving the caret.
                e.Handled = true;
                RevealLine(lineNumber);
            };

            double x = _view.ViewportLeft + Math.Max(0.0, _view.ViewportWidth - IndicatorDotSize - IndicatorDotRightMargin);
            double y = line.Top + Math.Max(0.0, (line.Height - IndicatorDotSize) / 2.0);

            Canvas.SetLeft(dot, x);
            Canvas.SetTop(dot, y);
            _messageLayer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, dot, dot, null);
        }

        // Inputs: the diagnostics collected for a single line.
        // Processing: stacks each full message as a wrapped, severity-colored text block.
        // Return behavior: a panel suitable for use as the indicator dot's tooltip content.
        private FrameworkElement BuildIndicatorTooltip(LineDiagnosticInfo info)
        {
            var panel = new StackPanel { MaxWidth = 600.0 };
            IReadOnlyList<DiagnosticEntry> diagnostics = info.Diagnostics;

            for (int i = 0; i < diagnostics.Count; i++)
            {
                DiagnosticEntry diagnostic = diagnostics[i];
                var messageBlock = new TextBlock
                {
                    Text = diagnostic.Message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = GetSeverityTextBrush(diagnostic.Severity),
                    FontFamily = _palette.MessageFontFamily,
                    FontSize = _palette.MessageFontSize
                };

                if (i > 0)
                {
                    messageBlock.Margin = new Thickness(0.0, 4.0, 0.0, 0.0);
                }

                panel.Children.Add(messageBlock);
            }

            return panel;
        }

        // Inputs: the line number whose indicator dot was clicked.
        // Processing: records the reveal and forces a layout + redraw so the line's badges appear and any
        // below-line space is reserved.
        // Return behavior: no value is returned; no-op if the line was already revealed.
        private void RevealLine(int lineNumber)
        {
            if (!_viewState.RevealLine(lineNumber))
            {
                return;
            }

            InvalidateLineOverlapCache();
            RequestImmediateLayoutRefresh();
            QueueRedraw();
        }

        private static Brush CreateIndicatorDotStrokeBrush()
        {
            var brush = new SolidColorBrush(Color.FromArgb(0x99, 0x00, 0x00, 0x00));
            brush.Freeze();
            return brush;
        }

        private Dictionary<int, LineBadgeLayout> BuildBadgeLayouts(
            ITextViewLineCollection viewLines,
            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine,
            Dictionary<int, double> lineBottomSpaces,
            HashSet<string> expandableMessageKeys)
        {
            var layouts = new Dictionary<int, LineBadgeLayout>();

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

                IReadOnlyList<DiagnosticEntry> diagnostics = info.Diagnostics;
                if (diagnostics.Count == 0)
                {
                    continue;
                }

                var rows = new List<BadgeLayout>(diagnostics.Count);
                bool hasExpandedRow = false;
                double totalRowsHeight = 0.0;

                for (int index = 0; index < diagnostics.Count; index++)
                {
                    DiagnosticEntry diagnostic = diagnostics[index];
                    string expansionKey = BuildExpansionKey(lineNumber, diagnostic);
                    bool isExpandable = diagnostic.IsMultiLine;
                    bool isExpanded = isExpandable && _viewState.IsMessageExpanded(expansionKey);
                    string badgeText = diagnostic.GetDisplayMessage(isExpanded);
                    bool showFullMessageToolTip = !isExpanded &&
                        (diagnostic.IsCollapsedMessageAbbreviated || IsCollapsedBadgeVisuallyAbbreviated(badgeText));
                    if (string.IsNullOrWhiteSpace(badgeText))
                    {
                        continue;
                    }

                    Size badgeSize = MeasureBadge(badgeText, isExpanded, isExpandable);
                    double rowHeight = Math.Max(
                        ErrLensViewState.MinimumMessageRowHeight,
                        badgeSize.Height + (MessageVerticalPadding * 2.0));

                    if (rows.Count > 0)
                    {
                        totalRowsHeight += MessageRowSpacing;
                    }

                    totalRowsHeight += rowHeight;
                    hasExpandedRow = hasExpandedRow || isExpanded;

                    if (isExpandable)
                    {
                        expandableMessageKeys.Add(expansionKey);
                    }

                    Uri detailUri = BuildDiagnosticDetailUri(diagnostic);
                    rows.Add(new BadgeLayout(
                        badgeText,
                        diagnostic.Message,
                        badgeSize,
                        diagnostic.Severity,
                        isExpandable,
                        isExpanded,
                        showFullMessageToolTip,
                        expansionKey,
                        detailUri,
                        rowHeight,
                        info.TriggerPosition));
                }

                if (rows.Count == 0)
                {
                    continue;
                }

                bool renderBelow = rows.Count > 1 || hasExpandedRow;
                if (!renderBelow)
                {
                    renderBelow = GetOrComputeLineOverlap(line, lineNumber, rows[0].Size.Width);
                }

                double bottomSpace = 0.0;
                if (renderBelow)
                {
                    bottomSpace = Math.Max(ErrLensViewState.MinimumMessageRowHeight, totalRowsHeight);
                    lineBottomSpaces[lineNumber] = bottomSpace;
                }

                layouts[lineNumber] = new LineBadgeLayout(rows, renderBelow, bottomSpace);
            }

            return layouts;
        }

        private static string BuildExpansionKey(int lineNumber, DiagnosticEntry diagnostic)
        {
            return lineNumber + "|" + ((int)diagnostic.Severity) + "|" + diagnostic.Message;
        }

        // 输入单条诊断，优先解析错误码并生成精确文档地址；无法识别时回退到 Learn 搜索页；没有可搜索内容时返回 null。
        private static Uri BuildDiagnosticDetailUri(DiagnosticEntry diagnostic)
        {
            if (diagnostic == null || string.IsNullOrWhiteSpace(diagnostic.Message))
            {
                return null;
            }

            // 诊断码通常比完整提示文本更稳定，例如 CS0103、CA1822、NETSDK1045。
            string diagnosticCode = ExtractDiagnosticCodeToken(diagnostic.Message);
            if (!string.IsNullOrWhiteSpace(diagnosticCode))
            {
                Uri knownUri = BuildKnownDiagnosticCodeUri(diagnosticCode);
                if (knownUri != null)
                {
                    return knownUri;
                }
            }

            // 未覆盖的语言服务仍可通过诊断码或截断后的消息文本进入 Microsoft Learn 搜索。
            string query = NormalizeDetailSearchQuery(diagnosticCode, diagnostic.Message);
            if (string.IsNullOrWhiteSpace(query))
            {
                return null;
            }

            return new Uri(LearnSearchUriPrefix + Uri.EscapeDataString(query), UriKind.Absolute);
        }

        // 输入诊断码字符串，将常见 .NET/VS 错误码映射到稳定的 Microsoft Learn 详情页；未知前缀返回 null。
        private static Uri BuildKnownDiagnosticCodeUri(string diagnosticCode)
        {
            if (string.IsNullOrWhiteSpace(diagnosticCode))
            {
                return null;
            }

            // Learn 文档 URL 使用小写错误码；这里只接受“固定前缀 + 数字”的确定格式，避免把普通单词误判为文档路径。
            string normalizedCode = diagnosticCode.Trim().ToLowerInvariant();
            if (normalizedCode.StartsWith("cs", StringComparison.Ordinal) && HasNumericSuffix(normalizedCode, 2))
            {
                return new Uri("https://learn.microsoft.com/dotnet/csharp/language-reference/compiler-messages/" + normalizedCode, UriKind.Absolute);
            }

            if (normalizedCode.StartsWith("bc", StringComparison.Ordinal) && HasNumericSuffix(normalizedCode, 2))
            {
                return new Uri("https://learn.microsoft.com/dotnet/visual-basic/language-reference/error-messages/" + normalizedCode, UriKind.Absolute);
            }

            if (normalizedCode.StartsWith("ca", StringComparison.Ordinal) && HasNumericSuffix(normalizedCode, 2))
            {
                return new Uri("https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/" + normalizedCode, UriKind.Absolute);
            }

            if (normalizedCode.StartsWith("ide", StringComparison.Ordinal) && HasNumericSuffix(normalizedCode, 3))
            {
                return new Uri("https://learn.microsoft.com/dotnet/fundamentals/code-analysis/style-rules/" + normalizedCode, UriKind.Absolute);
            }

            if (normalizedCode.StartsWith("netsdk", StringComparison.Ordinal) && HasNumericSuffix(normalizedCode, 6))
            {
                return new Uri("https://learn.microsoft.com/dotnet/core/tools/sdk-errors/" + normalizedCode, UriKind.Absolute);
            }

            if (normalizedCode.StartsWith("msb", StringComparison.Ordinal) && HasNumericSuffix(normalizedCode, 3))
            {
                return new Uri("https://learn.microsoft.com/visualstudio/msbuild/errors/" + normalizedCode, UriKind.Absolute);
            }

            if (normalizedCode.StartsWith("nu", StringComparison.Ordinal) && HasNumericSuffix(normalizedCode, 2))
            {
                return new Uri("https://learn.microsoft.com/nuget/reference/errors-and-warnings/" + normalizedCode, UriKind.Absolute);
            }

            return null;
        }

        // 输入待检查文本和前缀长度，确认前缀之后全部为数字；返回 true 表示可作为错误码路径片段使用。
        private static bool HasNumericSuffix(string value, int prefixLength)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length <= prefixLength)
            {
                return false;
            }

            // 逐字符检查比正则更轻量，也避免为编辑器频繁刷新路径引入额外分配。
            for (int index = prefixLength; index < value.Length; index++)
            {
                if (!char.IsDigit(value[index]))
                {
                    return false;
                }
            }

            return true;
        }

        // 输入可选诊断码和完整消息，生成用于搜索页的短查询文本；返回空字符串表示没有足够信息。
        private static string NormalizeDetailSearchQuery(string diagnosticCode, string message)
        {
            if (!string.IsNullOrWhiteSpace(diagnosticCode))
            {
                return diagnosticCode.Trim();
            }

            // 复用现有消息归一化逻辑，把多行 tooltip 合并成适合 URL 查询的一行文本。
            string normalizedMessage = NormalizeMessage(message);
            if (string.IsNullOrWhiteSpace(normalizedMessage))
            {
                return string.Empty;
            }

            normalizedMessage = normalizedMessage.Replace('\n', ' ');
            if (normalizedMessage.Length > DetailSearchMessageMaxLength)
            {
                // 限制查询长度，避免超长编译器提示生成笨重 URL。
                normalizedMessage = normalizedMessage.Substring(0, DetailSearchMessageMaxLength).TrimEnd();
            }

            return normalizedMessage;
        }

        private bool GetOrComputeLineOverlap(ITextViewLine line, int lineNumber, double badgeWidth)
        {
            if (_lineOverlapCache.TryGetValue(lineNumber, out LineOverlapCacheEntry cached) &&
                AreClose(cached.BadgeWidth, badgeWidth))
            {
                return cached.Overlaps;
            }

            double inlineLeft = GetInlineBadgeLeft(badgeWidth);
            double textRight = GetLineTextRight(line);
            bool overlaps = inlineLeft < textRight + InlineOverlapGap;
            _lineOverlapCache[lineNumber] = new LineOverlapCacheEntry(badgeWidth, overlaps);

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

            if (EnableErrorListDiagnostics)
            {
                try
                {
                    AddErrorListDiagnostics(diagnosticsByLine, snapshot, visibleSpans, options);
                }
                catch
                {
                    // Error List integration is optional. If a provider returns unexpected table data,
                    // keep the original editor IErrorTag diagnostics working instead of failing redraw.
                }
            }

            return diagnosticsByLine;
        }

#pragma warning disable VSTHRD010
        private void AddErrorListDiagnostics(
            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine,
            ITextSnapshot snapshot,
            NormalizedSnapshotSpanCollection visibleSpans,
            ErrLensColorPalette options)
        {
            // Inputs: current visible editor snapshot plus diagnostics already collected from editor tags.
            // Processing: enumerate Visual Studio Error List task items, keep items whose document matches
            // the current text buffer file and whose task row falls inside the visible line range, then
            // merge those build/code-sense tasks into the same per-line diagnostic map used by adornments.
            // Return behavior: no value is returned; diagnosticsByLine is updated in place.
            if (diagnosticsByLine == null || snapshot == null || visibleSpans == null || visibleSpans.Count == 0)
            {
                return;
            }

            string currentDocumentPath = GetCurrentDocumentPath(snapshot);
            if (string.IsNullOrWhiteSpace(currentDocumentPath))
            {
                return;
            }

            ErrorListVisibility visibility = GetErrorListVisibility();
            if (AddErrorTableSnapshotDiagnostics(diagnosticsByLine, currentDocumentPath, visibleSpans, options, visibility))
            {
                return;
            }

            if (AddErrorListTableDiagnostics(diagnosticsByLine, currentDocumentPath, visibleSpans, options, visibility))
            {
                return;
            }

            IVsTaskList taskList = GetTaskList();
            if (taskList == null)
            {
                return;
            }

            if (ErrorHandler.Failed(taskList.EnumTaskItems(out IVsEnumTaskItems enumerator)) || enumerator == null)
            {
                return;
            }

            int firstVisibleLine = visibleSpans[0].Start.GetContainingLine().LineNumber;
            int lastVisibleLine = visibleSpans[visibleSpans.Count - 1].End.GetContainingLine().LineNumber;
            var fetched = new uint[1];
            var items = new IVsTaskItem[1];
            int inspectedCount = 0;

            while (inspectedCount < MaxErrorListItemsPerRefresh &&
                ErrorHandler.Succeeded(enumerator.Next(1, items, fetched)) &&
                fetched[0] == 1)
            {
                inspectedCount++;
                IVsTaskItem item = items[0];
                items[0] = null;
                if (item == null)
                {
                    continue;
                }

                if (!TryReadErrorListDiagnostic(item, currentDocumentPath, firstVisibleLine, lastVisibleLine, options, visibility, out ErrorListDiagnostic diagnostic))
                {
                    continue;
                }

                AddSingleLineDiagnostic(diagnosticsByLine, diagnostic.LineNumber, diagnostic.Severity, diagnostic.Message);
            }
        }

        private bool AddErrorTableSnapshotDiagnostics(
            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine,
            string currentDocumentPath,
            NormalizedSnapshotSpanCollection visibleSpans,
            ErrLensColorPalette options,
            ErrorListVisibility visibility)
        {
            // Inputs: current diagnostic map, current document path, visible spans, options, and Error List
            // visibility flags.
            // Processing: enumerates cached backend ErrorsTable snapshots collected through ITableDataSink,
            // independent of whether the Error List tool window has been opened.
            // Return behavior: true when backend snapshots were available and enumerated; false allows other
            // Error List readers to run.
            List<ITableEntriesSnapshot> snapshots = GetErrorTableSnapshots();
            if (snapshots.Count == 0)
            {
                return false;
            }

            int firstVisibleLine = visibleSpans[0].Start.GetContainingLine().LineNumber;
            int lastVisibleLine = visibleSpans[visibleSpans.Count - 1].End.GetContainingLine().LineNumber;
            int inspectedCount = 0;
            int matchedCount = 0;

            foreach (ITableEntriesSnapshot snapshot in snapshots)
            {
                if (snapshot == null)
                {
                    continue;
                }

                for (int index = 0; index < snapshot.Count; index++)
                {
                    inspectedCount++;
                    if (inspectedCount > MaxErrorListItemsPerRefresh)
                    {
                        return true;
                    }

                    if (!TryReadErrorListSnapshotDiagnostic(snapshot, index, currentDocumentPath, firstVisibleLine, lastVisibleLine, options, visibility, out ErrorListDiagnostic diagnostic))
                    {
                        continue;
                    }

                    AddSingleLineDiagnostic(diagnosticsByLine, diagnostic.LineNumber, diagnostic.Severity, diagnostic.Message);
                    matchedCount++;
                }
            }

            if (matchedCount > 0)
            {
                LogActivity("Matched " + matchedCount + " Error List backend diagnostics for " + currentDocumentPath + ".");
            }

            return true;
        }

        private static bool AddErrorListTableDiagnostics(
            Dictionary<int, LineDiagnosticInfo> diagnosticsByLine,
            string currentDocumentPath,
            NormalizedSnapshotSpanCollection visibleSpans,
            ErrLensColorPalette options,
            ErrorListVisibility visibility)
        {
            // Inputs: current diagnostic map, current document path, visible spans, Err Lens options, and
            // Error List toolbar visibility.
            // Processing: reads the modern Error List WPF table entries that Visual Studio 2022/2026 uses
            // for build and IntelliSense diagnostics. Only visible table handles are considered, then each
            // row is filtered by source, severity, document path, and visible editor line range.
            // Return behavior: true means the modern table was available and enumerated; false lets callers
            // fall back to the older IVsTaskList path.
            IErrorList errorList = GetErrorList();
            IWpfTableControl tableControl = errorList == null ? null : errorList.TableControl;
            if (tableControl == null || tableControl.Entries == null)
            {
                return false;
            }

            int firstVisibleLine = visibleSpans[0].Start.GetContainingLine().LineNumber;
            int lastVisibleLine = visibleSpans[visibleSpans.Count - 1].End.GetContainingLine().LineNumber;
            int inspectedCount = 0;

            foreach (ITableEntryHandle handle in tableControl.Entries)
            {
                if (handle == null)
                {
                    continue;
                }

                if (!handle.IsVisible)
                {
                    continue;
                }

                inspectedCount++;
                if (inspectedCount > MaxErrorListItemsPerRefresh)
                {
                    break;
                }

                if (!TryReadErrorListTableDiagnostic(handle, currentDocumentPath, firstVisibleLine, lastVisibleLine, options, visibility, out ErrorListDiagnostic diagnostic))
                {
                    continue;
                }

                AddSingleLineDiagnostic(diagnosticsByLine, diagnostic.LineNumber, diagnostic.Severity, diagnostic.Message);
            }

            return true;
        }

        private void SubscribeToErrorTableSources()
        {
            // Inputs: no direct input; reads the imported Error List table manager provider.
            // Processing: subscribes a lightweight sink to all current ErrorsTable data sources so build
            // diagnostics are available even when the Error List tool window/table control is not open.
            // Return behavior: no value is returned; subscriptions are stored for disposal.
            if (_isClosed || _tableManagerProvider == null)
            {
                return;
            }

            try
            {
                ITableManager manager = _tableManagerProvider.GetTableManager(StandardTables.ErrorsTable);
                if (manager == null)
                {
                    return;
                }

                if (!ReferenceEquals(_errorTableManager, manager))
                {
                    UnsubscribeFromErrorTableSources();
                    _errorTableManager = manager;
                    _errorTableSourcesEventSubscribed = false;
                }

                if (!_errorTableSourcesEventSubscribed)
                {
                    _errorTableManager.SourcesChanged += OnErrorTableSourcesChanged;
                    _errorTableSourcesEventSubscribed = true;
                }

                foreach (ITableDataSource source in _errorTableManager.Sources)
                {
                    if (source == null || _errorTableSubscriptions.ContainsKey(source))
                    {
                        continue;
                    }

                    IDisposable subscription = source.Subscribe(_errorTableSink);
                    if (subscription != null)
                    {
                        _errorTableSubscriptions[source] = subscription;
                    }
                }

                if (!_loggedErrorTableSubscriptionState)
                {
                    _loggedErrorTableSubscriptionState = true;
                    LogActivity("Subscribed to " + _errorTableSubscriptions.Count + " Error List sources.");
                }
            }
            catch (Exception ex)
            {
                // Error List table subscription is best-effort; editor tag diagnostics still work.
                LogActivity("Error List table subscription failed: " + ex.Message);
            }
        }

        private void UnsubscribeFromErrorTableSources()
        {
            // Inputs: active Error List table subscriptions owned by this controller.
            // Processing: removes source-change event handlers and disposes all data-source subscriptions.
            // Return behavior: no value is returned.
            try
            {
                if (_errorTableManager != null && _errorTableSourcesEventSubscribed)
                {
                    _errorTableManager.SourcesChanged -= OnErrorTableSourcesChanged;
                }
            }
            catch
            {
                // Continue disposing individual subscriptions below.
            }

            _errorTableSourcesEventSubscribed = false;
            _errorTableManager = null;

            foreach (IDisposable subscription in _errorTableSubscriptions.Values)
            {
                try
                {
                    subscription.Dispose();
                }
                catch
                {
                    // Ignore cleanup failures during editor shutdown.
                }
            }

            _errorTableSubscriptions.Clear();
            lock (_errorTableGate)
            {
                _errorTableSink.Clear();
            }
        }

        private List<ITableEntriesSnapshot> GetErrorTableSnapshots()
        {
            // Inputs: cached Error List table data sink state.
            // Processing: copies the latest backend snapshots under a short lock so rendering can enumerate
            // them without holding the sink's mutation lock.
            // Return behavior: returns a snapshot list that may be empty.
            lock (_errorTableGate)
            {
                return _errorTableSink.GetSnapshots();
            }
        }

        private static IVsTaskList GetTaskList()
        {
            // Inputs: no direct input; reads the active Visual Studio service provider.
            // Processing: resolves SVsTaskList lazily. The package instance is preferred, but the global
            // provider is used as a fallback because MEF editor components can be created before package
            // initialization in some Visual Studio startup paths.
            // Return behavior: returns IVsTaskList when available; otherwise returns null.
            try
            {
                IServiceProvider serviceProvider = Err_LensPackage.Instance;
                IVsTaskList taskList = serviceProvider == null
                    ? null
                    : serviceProvider.GetService(typeof(SVsTaskList)) as IVsTaskList;
                if (taskList != null)
                {
                    return taskList;
                }

                return ServiceProvider.GlobalProvider.GetService(typeof(SVsTaskList)) as IVsTaskList;
            }
            catch
            {
                return null;
            }
        }

        private static IErrorList GetErrorList()
        {
            // Inputs: no direct input; reads the global Visual Studio service provider.
            // Processing: obtains the Error List service that exposes the active WPF table and filter state.
            // Return behavior: returns IErrorList when available; otherwise null.
            try
            {
                return ServiceProvider.GlobalProvider.GetService(typeof(IErrorList)) as IErrorList;
            }
            catch
            {
                return null;
            }
        }

        private static ErrorListVisibility GetErrorListVisibility()
        {
            // Inputs: no direct input; reads the active Error List tool-window state when available.
            // Processing: mirrors the Error List toolbar filters for source kind and severity. If the
            // service is unavailable, all values default to true so legacy behavior remains permissive.
            // Return behavior: returns immutable visibility flags used to filter IVsTaskList rows.
            try
            {
                IErrorList errorList = GetErrorList();
                if (errorList == null)
                {
                    return ErrorListVisibility.All;
                }

                return new ErrorListVisibility(
                    errorList.AreBuildErrorSourceEntriesShown,
                    errorList.AreOtherErrorSourceEntriesShown,
                    errorList.AreErrorsShown,
                    errorList.AreWarningsShown,
                    errorList.AreMessagesShown);
            }
            catch
            {
                return ErrorListVisibility.All;
            }
        }

        private static bool TryReadErrorListTableDiagnostic(
            ITableEntryHandle handle,
            string currentDocumentPath,
            int firstVisibleLine,
            int lastVisibleLine,
            ErrLensColorPalette options,
            ErrorListVisibility visibility,
            out ErrorListDiagnostic diagnostic)
        {
            // Inputs: one modern Error List table handle, current document path, visible line range, and
            // both Error List and Err Lens visibility settings.
            // Processing: reads the pinned table snapshot for stable column values, normalizes the row to a
            // file path, zero-based line, severity, source, and display message, then applies all filters.
            // Return behavior: true with a diagnostic when the row should render; otherwise false.
            diagnostic = null;

            if (handle == null || string.IsNullOrWhiteSpace(currentDocumentPath))
            {
                return false;
            }

            ITableEntriesSnapshot snapshot = null;
            try
            {
                snapshot = handle.PinSnapshot();
                if (snapshot == null || !handle.TryGetSnapshot(out snapshot, out int index))
                {
                    return false;
                }

                ErrorListSourceKind sourceKind = GetTableSourceKind(snapshot, index);
                if (!ShouldRenderErrorListSource(sourceKind, visibility))
                {
                    return false;
                }

                if (!TryGetTableDocumentPath(snapshot, index, out string documentPath) ||
                    string.IsNullOrWhiteSpace(documentPath) ||
                    !IsSameDocumentPath(documentPath, currentDocumentPath))
                {
                    return false;
                }

                if (!TryGetTableLineNumber(snapshot, index, firstVisibleLine, lastVisibleLine, out int lineNumber))
                {
                    return false;
                }

                ErrorSeverity severity = GetTableSeverity(snapshot, index);
                if (!ShouldRenderErrorListSeverity(severity, visibility) || !ShouldRenderSeverity(severity, options))
                {
                    return false;
                }

                string message = BuildTableDiagnosticMessage(snapshot, index);
                diagnostic = new ErrorListDiagnostic(lineNumber, severity, message);
                return true;
            }
            finally
            {
                try
                {
                    handle.UnpinSnapshot();
                }
                catch
                {
                    // Snapshot pin cleanup failure should not block editor rendering.
                }
            }
        }

        private static bool TryReadErrorListSnapshotDiagnostic(
            ITableEntriesSnapshot snapshot,
            int index,
            string currentDocumentPath,
            int firstVisibleLine,
            int lastVisibleLine,
            ErrLensColorPalette options,
            ErrorListVisibility visibility,
            out ErrorListDiagnostic diagnostic)
        {
            // Inputs: one backend Error List snapshot row, current document path, visible line range, and
            // visibility settings.
            // Processing: normalizes the row from table columns and applies the same filtering used for
            // WPF Error List rows.
            // Return behavior: true with a diagnostic when the row should render; otherwise false.
            diagnostic = null;

            if (snapshot == null || string.IsNullOrWhiteSpace(currentDocumentPath))
            {
                return false;
            }

            ErrorListSourceKind sourceKind = GetTableSourceKind(snapshot, index);
            if (!ShouldRenderErrorListSource(sourceKind, visibility))
            {
                return false;
            }

            if (!TryGetTableDocumentPath(snapshot, index, out string documentPath) ||
                string.IsNullOrWhiteSpace(documentPath) ||
                !IsSameDocumentPath(documentPath, currentDocumentPath))
            {
                return false;
            }

            if (!TryGetTableLineNumber(snapshot, index, firstVisibleLine, lastVisibleLine, out int lineNumber))
            {
                return false;
            }

            ErrorSeverity severity = GetTableSeverity(snapshot, index);
            if (!ShouldRenderErrorListSeverity(severity, visibility) || !ShouldRenderSeverity(severity, options))
            {
                return false;
            }

            string message = BuildTableDiagnosticMessage(snapshot, index);
            diagnostic = new ErrorListDiagnostic(lineNumber, severity, message);
            return true;
        }

        private static bool TryReadErrorListDiagnostic(
            IVsTaskItem item,
            string currentDocumentPath,
            int firstVisibleLine,
            int lastVisibleLine,
            ErrLensColorPalette options,
            ErrorListVisibility visibility,
            out ErrorListDiagnostic diagnostic)
        {
            // Inputs: one Error List task item, current file path, visible line range, and severity options.
            // Processing: extracts document, zero-based task line, category, and message through COM-style IVsTaskItem APIs,
            // rejects non-file/hidden/out-of-range rows, and maps VS categories to Err Lens severities.
            // Return behavior: true with a populated diagnostic when the item should render; otherwise false.
            diagnostic = null;

            if (item == null || string.IsNullOrWhiteSpace(currentDocumentPath))
            {
                return false;
            }

            if (!ShouldRenderErrorListSource(item, visibility))
            {
                return false;
            }

            if (ErrorHandler.Failed(item.Document(out string documentPath)) || string.IsNullOrWhiteSpace(documentPath))
            {
                return false;
            }

            if (!IsSameDocumentPath(documentPath, currentDocumentPath))
            {
                return false;
            }

            if (ErrorHandler.Failed(item.Line(out int taskListLine)) || taskListLine < 0)
            {
                return false;
            }

            int lineNumber = taskListLine;
            if (lineNumber < firstVisibleLine || lineNumber > lastVisibleLine)
            {
                return false;
            }

            ErrorSeverity severity = GetErrorListSeverity(item);
            if (!ShouldRenderErrorListSeverity(severity, visibility))
            {
                return false;
            }

            if (!ShouldRenderSeverity(severity, options))
            {
                return false;
            }

            string message = string.Empty;
            if (ErrorHandler.Succeeded(item.get_Text(out string text)))
            {
                message = NormalizeMessage(text);
            }

            diagnostic = new ErrorListDiagnostic(lineNumber, severity, message);
            return true;
        }

        private static bool ShouldRenderErrorListSource(IVsTaskItem item, ErrorListVisibility visibility)
        {
            // Inputs: Error List task item and current Error List source-filter state.
            // Processing: compares the item category against the Error List Build/Other toggles. Build and
            // CodeSense categories are mapped to their matching toolbar filters; unknown categories are
            // treated as Other, matching Visual Studio's non-build source bucket.
            // Return behavior: true keeps the item eligible for rendering; false hides it.
            if (item == null)
            {
                return false;
            }

            var categories = new[] { VSTASKCATEGORY.CAT_MISC };
            if (ErrorHandler.Failed(item.Category(categories)))
            {
                return visibility.ShowOtherSourceEntries;
            }

            if (categories[0] == VSTASKCATEGORY.CAT_BUILDCOMPILE)
            {
                return visibility.ShowBuildSourceEntries;
            }

            if (categories[0] == VSTASKCATEGORY.CAT_CODESENSE)
            {
                return visibility.ShowOtherSourceEntries;
            }

            return visibility.ShowOtherSourceEntries;
        }

        private static bool ShouldRenderErrorListSource(ErrorListSourceKind sourceKind, ErrorListVisibility visibility)
        {
            // Inputs: normalized modern Error List source kind and current source-filter state.
            // Processing: applies the Error List Build/Other toggles to table rows.
            // Return behavior: true keeps the row eligible for rendering; false hides it.
            if (sourceKind == ErrorListSourceKind.Build)
            {
                return visibility.ShowBuildSourceEntries;
            }

            return visibility.ShowOtherSourceEntries;
        }

        private static ErrorListSourceKind GetTableSourceKind(ITableEntriesSnapshot snapshot, int index)
        {
            // Inputs: Error List table snapshot and row index.
            // Processing: reads the ErrorSource column, accepting enum, numeric, and localized string forms.
            // Return behavior: returns Build when the row is a build diagnostic; otherwise Other.
            if (TryGetTableValue(snapshot, index, StandardTableColumnDefinitions.ErrorSource, out object source))
            {
                if (source is ErrorSource errorSource)
                {
                    return errorSource == ErrorSource.Build ? ErrorListSourceKind.Build : ErrorListSourceKind.Other;
                }

                if (source is int intSource)
                {
                    return intSource == (int)ErrorSource.Build ? ErrorListSourceKind.Build : ErrorListSourceKind.Other;
                }

                if (source is uint uintSource)
                {
                    return uintSource == (uint)ErrorSource.Build ? ErrorListSourceKind.Build : ErrorListSourceKind.Other;
                }

                string sourceText = Convert.ToString(source);
                if (!string.IsNullOrWhiteSpace(sourceText) &&
                    sourceText.IndexOf("build", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return ErrorListSourceKind.Build;
                }
            }

            return ErrorListSourceKind.Other;
        }

        private static ErrorSeverity GetTableSeverity(ITableEntriesSnapshot snapshot, int index)
        {
            // Inputs: Error List table snapshot and row index.
            // Processing: reads ErrorSeverity, accepting __VSERRORCATEGORY, numeric, and text forms.
            // Return behavior: returns the normalized Err Lens severity.
            if (TryGetTableValue(snapshot, index, StandardTableColumnDefinitions.ErrorSeverity, out object severity))
            {
                if (severity is __VSERRORCATEGORY category)
                {
                    return GetErrorCategorySeverity((uint)category);
                }

                if (severity is int intSeverity)
                {
                    return GetErrorCategorySeverity((uint)intSeverity);
                }

                if (severity is uint uintSeverity)
                {
                    return GetErrorCategorySeverity(uintSeverity);
                }

                string severityText = Convert.ToString(severity);
                if (!string.IsNullOrWhiteSpace(severityText))
                {
                    if (severityText.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return ErrorSeverity.Warning;
                    }

                    if (severityText.IndexOf("message", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        severityText.IndexOf("info", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return ErrorSeverity.Hint;
                    }
                }
            }

            return ErrorSeverity.Error;
        }

        private static ErrorSeverity GetErrorCategorySeverity(uint category)
        {
            // Inputs: Visual Studio error category numeric value.
            // Processing: maps EC_WARNING and EC_MESSAGE explicitly; every other value is treated as error.
            // Return behavior: returns the normalized Err Lens severity.
            if (category == (uint)__VSERRORCATEGORY.EC_WARNING)
            {
                return ErrorSeverity.Warning;
            }

            if (category == (uint)__VSERRORCATEGORY.EC_MESSAGE)
            {
                return ErrorSeverity.Hint;
            }

            return ErrorSeverity.Error;
        }

        private static bool TryGetTableLineNumber(ITableEntriesSnapshot snapshot, int index, int firstVisibleLine, int lastVisibleLine, out int lineNumber)
        {
            // Inputs: Error List table snapshot and row index.
            // Processing: reads the Line column. Different Error List providers have historically reported
            // either zero-based model lines or one-based display lines, so prefer the interpretation that
            // falls inside the current visible editor range.
            // Return behavior: true with a zero-based line number when available; otherwise false.
            lineNumber = -1;
            if (!TryGetTableValue(snapshot, index, StandardTableColumnDefinitions.Line, out object lineValue))
            {
                return false;
            }

            if (!TryConvertToInt(lineValue, out int rawLine) || rawLine <= 0)
            {
                return false;
            }

            if (rawLine >= firstVisibleLine && rawLine <= lastVisibleLine)
            {
                lineNumber = rawLine;
                return true;
            }

            int oneBasedConvertedLine = rawLine - 1;
            if (oneBasedConvertedLine >= firstVisibleLine && oneBasedConvertedLine <= lastVisibleLine)
            {
                lineNumber = oneBasedConvertedLine;
                return true;
            }

            return false;
        }

        private static bool TryGetTableDocumentPath(ITableEntriesSnapshot snapshot, int index, out string documentPath)
        {
            // Inputs: Error List table snapshot and row index.
            // Processing: reads the modern full-path key first because DocumentName can be just a display
            // filename in Error List rows. DisplayPath and DocumentName are retained as fallbacks for older
            // or non-standard providers.
            // Return behavior: true with non-empty path text when any known document column is available.
            if (TryGetTableString(snapshot, index, StandardTableKeyNames.Path, out documentPath))
            {
                return true;
            }

            if (TryGetTableString(snapshot, index, StandardTableKeyNames.DisplayPath, out documentPath))
            {
                return true;
            }

            return TryGetTableString(snapshot, index, StandardTableColumnDefinitions.DocumentName, out documentPath);
        }

        private static string BuildTableDiagnosticMessage(ITableEntriesSnapshot snapshot, int index)
        {
            // Inputs: Error List table snapshot and row index.
            // Processing: combines error code and text when both are available, mirroring the editor badge
            // format used for tag-derived diagnostics.
            // Return behavior: returns a normalized message string, or an empty string if columns are blank.
            TryGetTableString(snapshot, index, StandardTableColumnDefinitions.ErrorCode, out string code);
            TryGetTableString(snapshot, index, StandardTableColumnDefinitions.Text, out string text);
            return NormalizeMessage(ComposeDiagnosticMessage(code, text));
        }

        private static bool TryGetTableString(ITableEntriesSnapshot snapshot, int index, string columnName, out string value)
        {
            // Inputs: table snapshot, row index, and column name.
            // Processing: reads a column and converts non-null content to string.
            // Return behavior: true when non-empty text is available; otherwise false.
            value = string.Empty;
            if (!TryGetTableValue(snapshot, index, columnName, out object rawValue) || rawValue == null)
            {
                return false;
            }

            value = NormalizeMessage(Convert.ToString(rawValue));
            return !string.IsNullOrWhiteSpace(value);
        }

        private static bool TryGetTableValue(ITableEntriesSnapshot snapshot, int index, string columnName, out object value)
        {
            // Inputs: table snapshot, row index, and column name.
            // Processing: guards snapshot bounds and delegates to ITableEntriesSnapshot.TryGetValue.
            // Return behavior: true when the column exists and returned content; otherwise false.
            value = null;
            return snapshot != null &&
                index >= 0 &&
                index < snapshot.Count &&
                !string.IsNullOrWhiteSpace(columnName) &&
                snapshot.TryGetValue(index, columnName, out value) &&
                value != null;
        }

        private static bool TryConvertToInt(object value, out int result)
        {
            // Inputs: table column value that may be numeric or text.
            // Processing: converts common numeric representations without throwing.
            // Return behavior: true when conversion succeeds; otherwise false.
            result = 0;
            if (value is int intValue)
            {
                result = intValue;
                return true;
            }

            if (value is uint uintValue && uintValue <= int.MaxValue)
            {
                result = (int)uintValue;
                return true;
            }

            if (value is long longValue && longValue >= int.MinValue && longValue <= int.MaxValue)
            {
                result = (int)longValue;
                return true;
            }

            return int.TryParse(Convert.ToString(value), out result);
        }

        private static void LogActivity(string message)
        {
            // Inputs: diagnostic message intended for Visual Studio's ActivityLog.
            // Processing: writes a best-effort informational entry without affecting editor rendering.
            // Return behavior: no value is returned.
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            try
            {
                IVsActivityLog log = ServiceProvider.GlobalProvider.GetService(typeof(SVsActivityLog)) as IVsActivityLog;
                log?.LogEntry((uint)__ACTIVITYLOG_ENTRYTYPE.ALE_INFORMATION, ActivityLogSource, message);
            }
            catch
            {
                // Logging must never interfere with diagnostics rendering.
            }
        }

        private static bool ShouldRenderErrorListSeverity(ErrorSeverity severity, ErrorListVisibility visibility)
        {
            // Inputs: normalized severity and current Error List severity-filter state.
            // Processing: applies Error/Warning/Message toolbar toggles before Err Lens' own visibility
            // options, so editor adornments follow what the Error List is currently allowed to show.
            // Return behavior: true keeps the item eligible for rendering; false hides it.
            switch (severity)
            {
                case ErrorSeverity.Warning:
                    return visibility.ShowWarnings;
                case ErrorSeverity.Hint:
                    return visibility.ShowMessages;
                default:
                    return visibility.ShowErrors;
            }
        }

        private static ErrorSeverity GetErrorListSeverity(IVsTaskItem item)
        {
            // Inputs: Error List task item, optionally implementing IVsErrorItem.
            // Processing: prefers IVsErrorItem.GetCategory because C++ build diagnostics expose error vs
            // warning there; falls back to task priority only for older/non-standard providers.
            // Return behavior: returns the normalized Err Lens severity for rendering.
            if (item is IVsErrorItem errorItem &&
                ErrorHandler.Succeeded(errorItem.GetCategory(out uint category)))
            {
                if (category == (uint)__VSERRORCATEGORY.EC_WARNING)
                {
                    return ErrorSeverity.Warning;
                }

                if (category == (uint)__VSERRORCATEGORY.EC_MESSAGE)
                {
                    return ErrorSeverity.Hint;
                }

                return ErrorSeverity.Error;
            }

            var priorities = new[] { VSTASKPRIORITY.TP_NORMAL };
            if (ErrorHandler.Succeeded(item.get_Priority(priorities)) &&
                priorities[0] == VSTASKPRIORITY.TP_LOW)
            {
                return ErrorSeverity.Hint;
            }

            return ErrorSeverity.Warning;
        }
#pragma warning restore VSTHRD010

        private static string GetCurrentDocumentPath(ITextSnapshot snapshot)
        {
            // Inputs: current text snapshot.
            // Processing: asks the backing text buffer for ITextDocument, which exposes the physical file
            // path for normal code documents opened from projects or disk.
            // Return behavior: returns the file path when available; otherwise an empty string.
            if (snapshot == null || snapshot.TextBuffer == null)
            {
                return string.Empty;
            }

            if (snapshot.TextBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) &&
                document != null)
            {
                return document.FilePath ?? string.Empty;
            }

            return string.Empty;
        }

        private static bool IsSameDocumentPath(string left, string right)
        {
            // Inputs: two file paths that may differ by slash style, case, or relative/absolute form.
            // Processing: normalizes through Path.GetFullPath when possible and compares with Windows
            // case-insensitive path semantics.
            // Return behavior: true means both strings point at the same document path.
            string normalizedLeft = NormalizeDocumentPath(left);
            string normalizedRight = NormalizeDocumentPath(right);
            return !string.IsNullOrWhiteSpace(normalizedLeft) &&
                !string.IsNullOrWhiteSpace(normalizedRight) &&
                string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeDocumentPath(string path)
        {
            // Inputs: path-like text from either the editor buffer or Error List.
            // Processing: trims quotes, converts file URIs when needed, and resolves a full path; failures
            // fall back to slash-normalized text.
            // Return behavior: returns normalized text, or an empty string when input is blank.
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string normalized = path.Trim().Trim('"');
            if (Uri.TryCreate(normalized, UriKind.Absolute, out Uri uri) && uri.IsFile)
            {
                normalized = uri.LocalPath;
            }

            normalized = normalized.Replace('/', '\\');
            try
            {
                return System.IO.Path.GetFullPath(normalized);
            }
            catch
            {
                return normalized;
            }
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

                // Anchor Quick Info at the squiggle start on its first line, and at the line start for any
                // continuation lines of a multi-line span.
                int triggerPosition = lineNumber == startLine
                    ? mappedSpan.Start.Position
                    : mappedSpan.Snapshot.GetLineFromLineNumber(lineNumber).Start.Position;
                info.SetTriggerPositionIfUnset(triggerPosition);

                info.AddDiagnostic(severity, message);
            }
        }

        private static void AddSingleLineDiagnostic(Dictionary<int, LineDiagnosticInfo> diagnosticsByLine, int lineNumber, ErrorSeverity severity, string message)
        {
            // Inputs: target diagnostic dictionary, zero-based line number, severity, and message text.
            // Processing: creates the per-line bucket when needed and appends the diagnostic with existing
            // duplicate suppression.
            // Return behavior: no value is returned; diagnosticsByLine is updated in place.
            if (diagnosticsByLine == null || lineNumber < 0)
            {
                return;
            }

            if (!diagnosticsByLine.TryGetValue(lineNumber, out LineDiagnosticInfo info))
            {
                info = new LineDiagnosticInfo();
                diagnosticsByLine[lineNumber] = info;
            }

            info.AddDiagnostic(severity, message);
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

        private void DrawLineBackground(ITextViewLine line, LineDiagnosticInfo info, ErrLensColorPalette options)
        {
            if (options != null && !options.EnableLineAndBoxColoring)
            {
                return;
            }

            if ((options == null || !options.UseLineOutlineInsteadOfFill) && info.Diagnostics.Count > 1)
            {
                var segmentedBackground = new Grid
                {
                    Width = Math.Max(1.0, _view.ViewportWidth),
                    Height = Math.Max(1.0, line.Height),
                    IsHitTestVisible = false,
                    ClipToBounds = true
                };

                for (int i = 0; i < info.Diagnostics.Count; i++)
                {
                    DiagnosticEntry diagnostic = info.Diagnostics[i];
                    segmentedBackground.RowDefinitions.Add(new RowDefinition
                    {
                        Height = new GridLength(1.0, GridUnitType.Star)
                    });

                    var row = new Border
                    {
                        Background = GetLineBrush(diagnostic.Severity)
                    };

                    Grid.SetRow(row, i);
                    segmentedBackground.Children.Add(row);
                }

                Canvas.SetLeft(segmentedBackground, _view.ViewportLeft);
                Canvas.SetTop(segmentedBackground, line.Top);
                _lineLayer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, segmentedBackground, segmentedBackground, null);
                return;
            }

            Brush lineBrush = GetLineBrush(info.HighestSeverity);
            var rect = new Border
            {
                Width = Math.Max(1.0, _view.ViewportWidth),
                Height = Math.Max(1.0, line.Height),
                IsHitTestVisible = false
            };

            if (options != null && options.UseLineOutlineInsteadOfFill)
            {
                rect.Background = Brushes.Transparent;
                rect.BorderBrush = lineBrush;
                rect.BorderThickness = new Thickness(options.LineOutlineThickness);
            }
            else
            {
                rect.Background = lineBrush;
            }

            Canvas.SetLeft(rect, _view.ViewportLeft);
            Canvas.SetTop(rect, line.Top);

            _lineLayer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, rect, rect, null);
        }

        private void DrawMessageBadges(ITextViewLine line, int lineNumber, LineBadgeLayout lineLayout, bool renderBelow, ErrLensColorPalette options)
        {
            if (lineLayout == null || lineLayout.Rows.Count == 0)
            {
                return;
            }

            bool coloringEnabled = options == null || options.EnableLineAndBoxColoring;
            bool fillMessageBackground = coloringEnabled && (options == null || options.FillMessageBackground);
            bool colorMessageText = options == null || options.ColorMessageText;
            if (!renderBelow)
            {
                BadgeLayout inlineRow = lineLayout.Rows[0];
                Brush inlineTextBrush = colorMessageText
                    ? GetSeverityTextBrush(inlineRow.Severity)
                    : _palette.MessageForegroundBrush;

                Border inlineBadge = CreateBadgeElement(
                    inlineRow.Text,
                    inlineRow.FullMessage,
                    inlineRow.Severity,
                    inlineRow.TriggerPosition,
                    inlineRow.IsExpanded,
                    inlineRow.IsExpandable,
                    inlineRow.ShowFullMessageToolTip,
                    inlineTextBrush,
                    fillMessageBackground ? GetMessageBrush(inlineRow.Severity) : Brushes.Transparent,
                    inlineRow.ExpansionKey,
                    inlineRow.DetailUri,
                    true);

                // Render at the padded measured width so trailing characters are never clipped.
                inlineBadge.Width = inlineRow.Size.Width;

                double inlineX = GetInlineBadgeLeft(inlineRow.Size.Width);
                double inlineY = line.Top + Math.Max(0.0, (line.Height - inlineRow.Size.Height) / 2.0);

                Canvas.SetLeft(inlineBadge, inlineX);
                Canvas.SetTop(inlineBadge, inlineY);
                _messageLayer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, inlineBadge, inlineBadge, null);
                return;
            }

            double messageRowHeight = Math.Max(
                ErrLensViewState.MinimumMessageRowHeight,
                _viewState.GetMessageBottomSpace(line.Start.Snapshot, lineNumber));
            double currentTop = line.Bottom - messageRowHeight;

            for (int i = 0; i < lineLayout.Rows.Count; i++)
            {
                BadgeLayout row = lineLayout.Rows[i];
                Brush rowTextBrush = colorMessageText
                    ? GetSeverityTextBrush(row.Severity)
                    : _palette.MessageForegroundBrush;

                Border badge = CreateBadgeElement(
                    row.Text,
                    row.FullMessage,
                    row.Severity,
                    row.TriggerPosition,
                    row.IsExpanded,
                    row.IsExpandable,
                    row.ShowFullMessageToolTip,
                    rowTextBrush,
                    fillMessageBackground ? GetMessageBrush(row.Severity) : Brushes.Transparent,
                    row.ExpansionKey,
                    row.DetailUri,
                    true);

                // Render at the padded measured width so trailing characters are never clipped.
                badge.Width = row.Size.Width;

                double x = GetInlineBadgeLeft(row.Size.Width);
                double y = currentTop + Math.Max(0.0, (row.RowHeight - row.Size.Height) / 2.0);

                Canvas.SetLeft(badge, x);
                Canvas.SetTop(badge, y);
                _messageLayer.AddAdornment(AdornmentPositioningBehavior.OwnerControlled, null, badge, badge, null);

                currentTop += row.RowHeight;
                if (i < lineLayout.Rows.Count - 1)
                {
                    currentTop += MessageRowSpacing;
                }
            }
        }

        private Border CreateBadgeElement(
            string text,
            string fullMessage,
            ErrorSeverity severity,
            int triggerPosition,
            bool expanded,
            bool expandable,
            bool showFullMessageToolTip,
            Brush textBrush,
            Brush backgroundBrush,
            string expansionKey,
            Uri detailUri,
            bool enableInteraction)
        {
            var textBlock = new TextBlock
            {
                Foreground = textBrush,
                FontFamily = _palette.MessageFontFamily,
                FontSize = _palette.MessageFontSize,
                Margin = new Thickness(MessageHorizontalPadding, MessageVerticalPadding, MessageHorizontalPadding, MessageVerticalPadding),
                TextTrimming = expanded ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                TextWrapping = expanded ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center
            };

            // Force the same text metrics for both the off-tree MeasureBadge pass and the on-tree render.
            // Without this the measure runs in Ideal mode while the rendered badge inherits the editor's
            // Display mode, making the rendered text wider than measured and clipping trailing characters.
            TextOptions.SetTextFormattingMode(textBlock, TextFormattingMode.Display);

            // Split off a leading diagnostic code (e.g. "CS0103:" / "VCR003:") so its text remains
            // identifiable, but keep click behavior on the whole badge consistent: single-click does
            // nothing, double-click opens Visual Studio's built-in error details.
            BuildBadgeInlines(textBlock, text, detailUri);

            var layoutRoot = new DockPanel
            {
                LastChildFill = true
            };

            if (expandable)
            {
                Path expandGlyph = CreateExpandGlyph(expanded, textBrush);
                DockPanel.SetDock(expandGlyph, Dock.Right);
                layoutRoot.Children.Add(expandGlyph);

                if (enableInteraction)
                {
                    expandGlyph.Cursor = Cursors.Hand;
                    expandGlyph.MouseLeftButtonDown += (sender, e) =>
                    {
                        e.Handled = true;
                        ToggleMessageExpansion(expansionKey);
                    };
                }
            }

            layoutRoot.Children.Add(textBlock);

            var badge = new Border
            {
                Child = layoutRoot,
                Background = backgroundBrush,
                CornerRadius = new CornerRadius(MessageCornerRadius),
                IsHitTestVisible = enableInteraction,
                MaxWidth = GetBadgeMaxWidth()
            };

            if (enableInteraction)
            {
                if (showFullMessageToolTip && !string.IsNullOrWhiteSpace(fullMessage))
                {
                    badge.ToolTip = CreateFullMessageToolTip(
                        fullMessage,
                        _palette.TooltipLineCount,
                        _palette.MessageFontFamily,
                        _palette.MessageFontSize);
                    ToolTipService.SetInitialShowDelay(badge, 150);
                    ToolTipService.SetShowDuration(badge, 60000);
                    ToolTipService.SetBetweenShowDelay(badge, 0);
                }

                badge.MouseLeftButtonDown += (sender, e) =>
                {
                    e.Handled = true;
                    if (e.ClickCount >= 2)
                    {
                        ShowVsErrorDetails(triggerPosition, severity, string.IsNullOrWhiteSpace(fullMessage) ? text : fullMessage, badge);
                    }
                };

            }

            return badge;
        }

        private static ToolTip CreateFullMessageToolTip(string message, int maxLineCount, FontFamily fontFamily, double fontSize)
        {
            int safeMaxLineCount = Math.Max(1, maxLineCount);
            double safeFontSize = NormalizeMessageFontSize(fontSize);
            double lineHeight = Math.Ceiling(safeFontSize * 1.35);
            return new ToolTip
            {
                Content = new TextBlock
                {
                    Text = message ?? string.Empty,
                    FontFamily = fontFamily ?? new FontFamily(DefaultMessageFontFamilyName),
                    FontSize = safeFontSize,
                    LineHeight = lineHeight,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxHeight = lineHeight * safeMaxLineCount,
                    ClipToBounds = true,
                    MaxWidth = 800.0
                }
            };
        }

        // Inputs: the badge text block, its display text, and the optional online-docs target.
        // Processing: when the text begins (after optional leading whitespace) with a diagnostic code and a
        // docs URL exists, splits the text into a code run plus the remaining runs; otherwise sets plain text.
        // Return behavior: returns the code Run when a split happened (so the caller can wire its click), else null.
        private Run BuildBadgeInlines(TextBlock textBlock, string text, Uri detailUri)
        {
            if (string.IsNullOrEmpty(text) || detailUri == null)
            {
                textBlock.Text = text;
                return null;
            }

            string code = ExtractDiagnosticCodeToken(text);
            if (string.IsNullOrEmpty(code))
            {
                textBlock.Text = text;
                return null;
            }

            int codeStart = text.IndexOf(code, StringComparison.Ordinal);
            if (codeStart < 0)
            {
                textBlock.Text = text;
                return null;
            }

            // Only treat the code as a clickable prefix when nothing but whitespace precedes it, so codes
            // appearing mid-sentence are left as plain text.
            for (int i = 0; i < codeStart; i++)
            {
                if (!char.IsWhiteSpace(text[i]))
                {
                    textBlock.Text = text;
                    return null;
                }
            }

            int codeEnd = codeStart + code.Length;
            if (codeEnd < text.Length && (text[codeEnd] == ':' || text[codeEnd] == '：'))
            {
                codeEnd++;
            }

            string before = text.Substring(0, codeStart);
            string codeText = text.Substring(codeStart, codeEnd - codeStart);
            string rest = text.Substring(codeEnd);

            textBlock.Text = string.Empty;
            if (before.Length > 0)
            {
                textBlock.Inlines.Add(new Run(before));
            }

            var codeRun = new Run(codeText);
            textBlock.Inlines.Add(codeRun);

            if (rest.Length > 0)
            {
                textBlock.Inlines.Add(new Run(rest));
            }

            return codeRun;
        }

        // Inputs: the squiggle position to navigate to (-1 if none), severity, full message, badge anchor.
        // Processing: moves the caret onto the diagnostic, then brings Visual Studio's Error List (its
        // diagnostic details window) to the front and gives it focus; falls back to an in-editor popup when
        // the window cannot be surfaced.
        // Return behavior: no value is returned.
        private void ShowVsErrorDetails(int triggerPosition, ErrorSeverity severity, string message, UIElement anchor)
        {
            // Dismiss our fallback popup if it is open so the two detail views never overlap.
            if (_detailPopup != null)
            {
                _detailPopup.IsOpen = false;
                _detailPopup = null;
            }

            // Move the caret onto the diagnostic so the editor lines up with what the details window shows.
            NavigateCaretTo(triggerPosition);

            if (!ActivateErrorListWindow())
            {
                // The Error List could not be surfaced; show the full message inline as a fallback.
                ShowInternalDetailsPopup(anchor, severity, message);
            }
        }

        private void NavigateCaretTo(int position)
        {
            ITextSnapshot snapshot = _view.TextSnapshot;
            if (snapshot == null || position < 0 || position > snapshot.Length)
            {
                return;
            }

            try
            {
                var point = new SnapshotPoint(snapshot, position);
                _view.Caret.MoveTo(point);
                _view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0));
            }
            catch
            {
                // Caret navigation is best-effort; never let it break the click handler.
            }
        }

        // Inputs: none (uses the global shell service).
        // Processing: locates the Error List tool window by its well-known GUID, forcing creation if needed,
        // then shows it — which both surfaces the window and transfers focus to it.
        // Return behavior: true when the window was shown; false if the shell service was unavailable.
        private static bool ActivateErrorListWindow()
        {
            // This is only ever reached from a UI-thread mouse click, so the shell access below is safe.
#pragma warning disable VSTHRD010
            try
            {
                // Standard GUID of the Error List tool window (EnvDTE vsWindowKindErrorList).
                var errorListGuid = new Guid("D78612C7-9962-4B83-95D9-268046DAD23A");
                if (ServiceProvider.GlobalProvider.GetService(typeof(SVsUIShell)) is IVsUIShell uiShell &&
                    ErrorHandler.Succeeded(uiShell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref errorListGuid, out IVsWindowFrame frame)) &&
                    frame != null)
                {
                    return ErrorHandler.Succeeded(frame.Show());
                }
            }
            catch
            {
                // Fall back to the inline popup when the shell service is not available.
            }
#pragma warning restore VSTHRD010

            return false;
        }

        // Inputs: the badge to anchor against, the diagnostic severity, and the full message text.
        // Processing: shows a single dismiss-on-click-away tooltip-styled popup with the complete message,
        // replacing any popup already open so details never stack up.
        // Return behavior: no value is returned.
        private void ShowInternalDetailsPopup(UIElement anchor, ErrorSeverity severity, string message)
        {
            if (_detailPopup != null)
            {
                _detailPopup.IsOpen = false;
                _detailPopup = null;
            }

            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            var content = new Border
            {
                Background = SystemColors.InfoBrush,
                BorderBrush = GetMessageBrush(severity),
                BorderThickness = new Thickness(1.0),
                CornerRadius = new CornerRadius(MessageCornerRadius),
                Padding = new Thickness(8.0, 6.0, 8.0, 6.0),
                MaxWidth = 600.0,
                Child = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = SystemColors.InfoTextBrush,
                    FontFamily = _palette.MessageFontFamily,
                    FontSize = _palette.MessageFontSize
                }
            };

            var popup = new System.Windows.Controls.Primitives.Popup
            {
                Child = content,
                PlacementTarget = anchor,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade
            };

            _detailPopup = popup;

            // Defer opening to after the current mouse-down has finished routing. Opening a StaysOpen=false
            // popup synchronously inside the click handler makes WPF treat that same click as an outside
            // press and dismiss the popup immediately, so it appears to never show.
#pragma warning disable VSTHRD001, VSTHRD110
            _view.VisualElement.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed && ReferenceEquals(_detailPopup, popup))
                {
                    popup.IsOpen = true;
                }
            }), DispatcherPriority.Input);
#pragma warning restore VSTHRD001, VSTHRD110
        }

        private static Path CreateExpandGlyph(bool expanded, Brush foreground)
        {
            return new Path
            {
                Width = ExpandGlyphSize,
                Height = ExpandGlyphSize,
                Stretch = Stretch.Fill,
                Fill = foreground,
                Margin = new Thickness(ExpandGlyphHorizontalMargin, 0.0, ExpandGlyphHorizontalMargin, 0.0),
                VerticalAlignment = VerticalAlignment.Center,
                Data = Geometry.Parse(expanded ? "M0,0 L1,0 L0.5,1 Z" : "M0,0 L1,0.5 L0,1 Z")
            };
        }

        private void ToggleMessageExpansion(string expansionKey)
        {
            if (string.IsNullOrWhiteSpace(expansionKey) || !_viewState.ToggleMessageExpanded(expansionKey))
            {
                return;
            }

            // Expansion can change line heights and overlap decisions; re-evaluate once immediately.
            InvalidateLineOverlapCache();
            RequestImmediateLayoutRefresh();
            QueueRedraw();
        }

        private static void OpenDiagnosticDetail(Uri detailUri)
        {
            if (detailUri == null)
            {
                return;
            }

            try
            {
                // 使用 ShellExecute 交给系统默认浏览器处理，避免 VS 扩展进程直接依赖某个浏览器路径。
                Process.Start(new ProcessStartInfo
                {
                    FileName = detailUri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch
            {
                // 打开帮助页面失败时不打断编辑器输入流程；下一次点击仍可重试。
            }
        }

        private void RequestImmediateLayoutRefresh()
        {
            if (_isClosed)
            {
                return;
            }

            _view.QueueSpaceReservationStackRefresh();

            if (_view.InLayout)
            {
                _view.VisualElement.InvalidateMeasure();
                _view.VisualElement.InvalidateArrange();
                return;
            }

            ITextViewLineCollection currentLines = _view.TextViewLines;
            ITextViewLine anchorLine = currentLines == null ? null : currentLines.FirstVisibleLine;
            if (anchorLine == null)
            {
                _view.VisualElement.InvalidateMeasure();
                _view.VisualElement.InvalidateArrange();
                return;
            }

            double anchorDistanceFromTop = Math.Max(0.0, anchorLine.Top - _view.ViewportTop);
            try
            {
                _view.DisplayTextLineContainingBufferPosition(anchorLine.Start, anchorDistanceFromTop, ViewRelativePosition.Top);
            }
            catch
            {
                _view.VisualElement.InvalidateMeasure();
                _view.VisualElement.InvalidateArrange();
            }
        }

        private double GetInlineBadgeLeft(double badgeWidth)
        {
            return _view.ViewportLeft + Math.Max(MessageHorizontalPadding, _view.ViewportWidth - badgeWidth - MessageHorizontalPadding);
        }

        private double GetBadgeMaxWidth()
        {
            double availableWidth = Math.Max(1.0, _view.ViewportWidth - (MessageHorizontalPadding * 2.0));
            return Math.Max(MinimumBadgeWidth, availableWidth);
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

        private Size MeasureBadge(string text, bool expanded, bool expandable)
        {
            double maxWidth = GetBadgeMaxWidth();
            Size desiredSize = MeasureBadgeDesiredSize(text, expanded, expandable, maxWidth);

            // Round up and pad the width so the rendered badge always has room for the full text; cap at
            // the available width so genuinely long messages still ellipsize instead of overflowing.
            double paddedWidth = Math.Min(maxWidth, Math.Ceiling(desiredSize.Width) + BadgeTextWidthSlack);
            return new Size(paddedWidth, desiredSize.Height);
        }

        private bool IsCollapsedBadgeVisuallyAbbreviated(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            double maxWidth = GetBadgeMaxWidth();
            Size desiredSize = MeasureBadgeDesiredSize(text, false, false, double.PositiveInfinity);
            return Math.Ceiling(desiredSize.Width) + BadgeTextWidthSlack > maxWidth;
        }

        private Size MeasureBadgeDesiredSize(string text, bool expanded, bool expandable, double maxWidth)
        {
            Border badge = CreateBadgeElement(
                text,
                text,
                ErrorSeverity.Error,
                -1,
                expanded,
                expandable,
                false,
                Brushes.White,
                Brushes.Transparent,
                string.Empty,
                null,
                false);

            badge.MaxWidth = maxWidth;
            badge.Measure(new Size(maxWidth, double.PositiveInfinity));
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

        private Brush GetSeverityTextBrush(ErrorSeverity severity)
        {
            switch (severity)
            {
                case ErrorSeverity.Warning:
                    return _palette.WarningTextBrush;
                case ErrorSeverity.Hint:
                    return _palette.HintTextBrush;
                default:
                    return _palette.ErrorTextBrush;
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
            // Inputs: normalized diagnostic severity plus the current options snapshot.
            // Processing: each severity is checked against its matching options check box.
            // Return behavior: true keeps the diagnostic visible; false removes its line and badge adornments.
            switch (severity)
            {
                case ErrorSeverity.Warning:
                    return options == null || options.ShowWarnings;
                case ErrorSeverity.Hint:
                    return options == null || options.ShowHints;
                default:
                    return options == null || options.ShowErrors;
            }
        }

        private static string ExtractMessage(object tooltipContent)
        {
            var candidates = new List<string>();
            CollectMessageCandidates(tooltipContent, candidates, 0);
            string description = SelectBestMessageCandidate(candidates);
            string code = SelectDiagnosticCodeCandidate(candidates);
            return NormalizeMessage(ComposeDiagnosticMessage(code, description));
        }

        private static void CollectMessageCandidates(object tooltipContent, IList<string> candidates, int depth)
        {
            if (tooltipContent == null || candidates == null || depth > 8)
            {
                return;
            }

            if (tooltipContent is string message)
            {
                AddMessageCandidate(candidates, message);
                return;
            }

            if (tooltipContent is ClassifiedTextElement classifiedTextElement)
            {
                string runsText = ExtractClassifiedTextRuns(classifiedTextElement.Runs);
                AddMessageCandidate(candidates, runsText);
            }

            if (tooltipContent is ContainerElement containerElement)
            {
                CollectCandidatesFromCollection(containerElement.Elements, candidates, depth + 1);
            }

            else if (tooltipContent is IEnumerable collection)
            {
                CollectCandidatesFromCollection(collection, candidates, depth + 1);
            }

            string fallback = tooltipContent.ToString();
            if (!LooksLikeTypeName(fallback, tooltipContent.GetType()))
            {
                AddMessageCandidate(candidates, fallback);
            }
        }

        private static void CollectCandidatesFromCollection(IEnumerable collection, IList<string> candidates, int depth)
        {
            if (collection == null || candidates == null)
            {
                return;
            }

            foreach (object item in collection)
            {
                CollectMessageCandidates(item, candidates, depth);
            }
        }

        private static void AddMessageCandidate(IList<string> candidates, string candidate)
        {
            if (candidates == null || string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            string normalized = NormalizeMessage(candidate);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                candidates.Add(normalized);
            }
        }

        private static string ExtractClassifiedTextRuns(IEnumerable<ClassifiedTextRun> runs)
        {
            if (runs == null)
            {
                return string.Empty;
            }

            string result = string.Empty;
            foreach (ClassifiedTextRun run in runs)
            {
                if (run == null || string.IsNullOrWhiteSpace(run.Text))
                {
                    continue;
                }

                result += run.Text;
            }

            return result;
        }

        private static string SelectBestMessageCandidate(IList<string> candidates)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return string.Empty;
            }

            string best = string.Empty;
            int bestScore = int.MinValue;

            foreach (string candidate in candidates)
            {
                int score = ScoreMessageCandidate(candidate);
                if (score > bestScore)
                {
                    best = candidate;
                    bestScore = score;
                }
            }

            return best;
        }

        private static string SelectDiagnosticCodeCandidate(IList<string> candidates)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return string.Empty;
            }

            foreach (string candidate in candidates)
            {
                string token = ExtractDiagnosticCodeToken(candidate);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    return token;
                }
            }

            return string.Empty;
        }

        private static string ComposeDiagnosticMessage(string code, string description)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return description ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(description))
            {
                return code;
            }

            if (description.IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return description;
            }

            if (IsLikelyDiagnosticCodeOnly(description))
            {
                return code;
            }

            return code + ": " + description;
        }

        private static string ExtractDiagnosticCodeToken(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return string.Empty;
            }

            string[] tokens = message.Split(new[] { ' ', '\t', ':', '：', ',', ';', '(', ')', '[', ']', '{', '}', '<', '>' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in tokens)
            {
                string token = raw.Trim().Trim('.', '!', '?', '"', '\'', '`');
                if (!IsLikelyDiagnosticCodeOnly(token))
                {
                    continue;
                }

                if (CountDigits(token) < 2)
                {
                    continue;
                }

                return token;
            }

            return string.Empty;
        }

        private static int ScoreMessageCandidate(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return int.MinValue;
            }

            int score = message.Length;

            if (IsLikelyDiagnosticCodeOnly(message))
            {
                score -= 1000;
            }

            if (ContainsWhitespace(message))
            {
                score += 40;
            }

            if (ContainsLetter(message))
            {
                score += 20;
            }

            if (ContainsCjkCharacter(message))
            {
                score += 25;
            }

            if (message.IndexOf(':') >= 0 || message.IndexOf('：') >= 0)
            {
                score += 10;
            }

            if (!ContainsWhitespace(message) && message.Length <= 12)
            {
                score -= 60;
            }

            return score;
        }

        private static bool IsLikelyDiagnosticCodeOnly(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            string trimmed = message.Trim();
            if (trimmed.Length < 3 || trimmed.Length > 12)
            {
                return false;
            }

            int index = 0;
            while (index < trimmed.Length && char.IsLetter(trimmed[index]))
            {
                index++;
            }

            if (index == 0 || index == trimmed.Length)
            {
                return false;
            }

            while (index < trimmed.Length && char.IsDigit(trimmed[index]))
            {
                index++;
            }

            return index == trimmed.Length;
        }

        private static int CountDigits(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return 0;
            }

            int count = 0;
            foreach (char ch in value)
            {
                if (char.IsDigit(ch))
                {
                    count++;
                }
            }

            return count;
        }

        private static bool ContainsWhitespace(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            foreach (char ch in value)
            {
                if (char.IsWhiteSpace(ch))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsLetter(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            foreach (char ch in value)
            {
                if (char.IsLetter(ch))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsCjkCharacter(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            foreach (char ch in value)
            {
                if (ch >= '\u4E00' && ch <= '\u9FFF')
                {
                    return true;
                }
            }

            return false;
        }

        private static bool LooksLikeTypeName(string value, Type type)
        {
            if (string.IsNullOrWhiteSpace(value) || type == null)
            {
                return false;
            }

            string trimmed = value.Trim();
            return string.Equals(trimmed, type.FullName, StringComparison.Ordinal) ||
                string.Equals(trimmed, type.Name, StringComparison.Ordinal);
        }

        private static string NormalizeMessage(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string normalized = value.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split(new[] { '\n' }, StringSplitOptions.None);
            var cleanedLines = new List<string>(lines.Length);

            foreach (string line in lines)
            {
                string trimmed = line == null ? string.Empty : line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                cleanedLines.Add(trimmed);
            }

            if (cleanedLines.Count == 0)
            {
                return string.Empty;
            }

            normalized = string.Join("\n", cleanedLines);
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

        private static Brush CreateLineGradientBrush(Color baseColor, byte leftAlpha, byte rightAlpha)
        {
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

        private static Brush CreateLineSolidBrush(Color baseColor, byte alpha)
        {
            Color color = Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
            return CreateFrozenBrush(color);
        }

        private static FontFamily CreateMessageFontFamily(string fontFamilyName)
        {
            string resolved = string.IsNullOrWhiteSpace(fontFamilyName) ? DefaultMessageFontFamilyName : fontFamilyName.Trim();
            try
            {
                return new FontFamily(resolved);
            }
            catch
            {
                return new FontFamily(DefaultMessageFontFamilyName);
            }
        }

        private static double NormalizeMessageFontSize(double fontSize)
        {
            if (double.IsNaN(fontSize) || double.IsInfinity(fontSize))
            {
                return DefaultMessageFontSize;
            }

            if (fontSize < 6.0 || fontSize > 72.0)
            {
                return DefaultMessageFontSize;
            }

            return fontSize;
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
                Brush messageForegroundBrush,
                Brush errorTextBrush,
                Brush warningTextBrush,
                Brush hintTextBrush,
                FontFamily messageFontFamily,
                double messageFontSize,
                int tooltipLineCount)
            {
                ErrorLineBrush = errorLineBrush;
                WarningLineBrush = warningLineBrush;
                HintLineBrush = hintLineBrush;
                ErrorMessageBrush = errorMessageBrush;
                WarningMessageBrush = warningMessageBrush;
                HintMessageBrush = hintMessageBrush;
                MessageForegroundBrush = messageForegroundBrush;
                ErrorTextBrush = errorTextBrush;
                WarningTextBrush = warningTextBrush;
                HintTextBrush = hintTextBrush;
                MessageFontFamily = messageFontFamily;
                MessageFontSize = messageFontSize;
                TooltipLineCount = tooltipLineCount;
            }

            public Brush ErrorLineBrush { get; }

            public Brush WarningLineBrush { get; }

            public Brush HintLineBrush { get; }

            public Brush ErrorMessageBrush { get; }

            public Brush WarningMessageBrush { get; }

            public Brush HintMessageBrush { get; }

            public Brush MessageForegroundBrush { get; }

            public Brush ErrorTextBrush { get; }

            public Brush WarningTextBrush { get; }

            public Brush HintTextBrush { get; }

            public FontFamily MessageFontFamily { get; }

            public double MessageFontSize { get; }

            public int TooltipLineCount { get; }

            public static RenderPalette From(ErrLensColorPalette colors)
            {
                Color errorBadgeColor = colors.ErrorColor;
                errorBadgeColor.A = 0xFF;

                Color warningBadgeColor = colors.WarningColor;
                warningBadgeColor.A = 0xFF;

                Color hintBadgeColor = colors.HintColor;
                hintBadgeColor.A = 0xFF;

                Brush errorLineBrush = colors.UseGradientBackground
                    ? CreateLineGradientBrush(colors.ErrorColor, colors.LineGradientLeftAlpha, colors.LineGradientRightAlpha)
                    : CreateLineSolidBrush(colors.ErrorColor, colors.LineGradientRightAlpha);

                Brush warningLineBrush = colors.UseGradientBackground
                    ? CreateLineGradientBrush(colors.WarningColor, colors.LineGradientLeftAlpha, colors.LineGradientRightAlpha)
                    : CreateLineSolidBrush(colors.WarningColor, colors.LineGradientRightAlpha);

                Brush hintLineBrush = colors.UseGradientBackground
                    ? CreateLineGradientBrush(colors.HintColor, colors.LineGradientLeftAlpha, colors.LineGradientRightAlpha)
                    : CreateLineSolidBrush(colors.HintColor, colors.LineGradientRightAlpha);

                FontFamily messageFontFamily = CreateMessageFontFamily(colors.MessageFontFamily);
                double messageFontSize = NormalizeMessageFontSize(colors.MessageFontSize);

                return new RenderPalette(
                    errorLineBrush,
                    warningLineBrush,
                    hintLineBrush,
                    CreateFrozenBrush(errorBadgeColor),
                    CreateFrozenBrush(warningBadgeColor),
                    CreateFrozenBrush(hintBadgeColor),
                    CreateFrozenBrush(colors.MessageTextColor),
                    CreateFrozenBrush(colors.ErrorColor),
                    CreateFrozenBrush(colors.WarningColor),
                    CreateFrozenBrush(colors.HintColor),
                    messageFontFamily,
                    messageFontSize,
                    colors.TooltipLineCount);
            }
        }

        private sealed class LineBadgeLayout
        {
            public LineBadgeLayout(IReadOnlyList<BadgeLayout> rows, bool renderBelow, double totalHeight)
            {
                Rows = rows;
                RenderBelow = renderBelow;
                TotalHeight = totalHeight;
            }

            public IReadOnlyList<BadgeLayout> Rows { get; }

            public bool RenderBelow { get; }

            public double TotalHeight { get; }
        }

        private sealed class BadgeLayout
        {
            public BadgeLayout(
                string text,
                string fullMessage,
                Size size,
                ErrorSeverity severity,
                bool isExpandable,
                bool isExpanded,
                bool showFullMessageToolTip,
                string expansionKey,
                Uri detailUri,
                double rowHeight,
                int triggerPosition)
            {
                Text = text;
                FullMessage = fullMessage;
                Size = size;
                Severity = severity;
                IsExpandable = isExpandable;
                IsExpanded = isExpanded;
                ShowFullMessageToolTip = showFullMessageToolTip;
                ExpansionKey = expansionKey;
                DetailUri = detailUri;
                RowHeight = rowHeight;
                TriggerPosition = triggerPosition;
            }

            public string Text { get; }

            public string FullMessage { get; }

            public int TriggerPosition { get; }

            public Size Size { get; }

            public ErrorSeverity Severity { get; }

            public bool IsExpandable { get; }

            public bool IsExpanded { get; }

            public bool ShowFullMessageToolTip { get; }

            public string ExpansionKey { get; }

            public Uri DetailUri { get; }

            public double RowHeight { get; }
        }

        private sealed class LineOverlapCacheEntry
        {
            public LineOverlapCacheEntry(double badgeWidth, bool overlaps)
            {
                BadgeWidth = badgeWidth;
                Overlaps = overlaps;
            }

            public double BadgeWidth { get; }

            public bool Overlaps { get; }
        }

        private sealed class ErrorListDiagnostic
        {
            // Inputs: zero-based editor line number, normalized severity, and Error List message text.
            // Processing: stores the data extracted from an IVsTaskItem in a small immutable transfer object
            // so COM interop details stay outside the rendering pipeline.
            // Return behavior: constructors do not return a value; properties expose captured values.
            public ErrorListDiagnostic(int lineNumber, ErrorSeverity severity, string message)
            {
                LineNumber = lineNumber;
                Severity = severity;
                Message = message ?? string.Empty;
            }

            public int LineNumber { get; }

            public ErrorSeverity Severity { get; }

            public string Message { get; }
        }

        private sealed class ErrorListVisibility
        {
            // Inputs: Error List toolbar source and severity visibility flags.
            // Processing: stores a stable snapshot so a single redraw uses consistent filtering decisions
            // while enumerating IVsTaskList rows.
            // Return behavior: constructors do not return a value; properties expose captured flags.
            public static readonly ErrorListVisibility All = new ErrorListVisibility(true, true, true, true, true);

            public ErrorListVisibility(
                bool showBuildSourceEntries,
                bool showOtherSourceEntries,
                bool showErrors,
                bool showWarnings,
                bool showMessages)
            {
                ShowBuildSourceEntries = showBuildSourceEntries;
                ShowOtherSourceEntries = showOtherSourceEntries;
                ShowErrors = showErrors;
                ShowWarnings = showWarnings;
                ShowMessages = showMessages;
            }

            public bool ShowBuildSourceEntries { get; }

            public bool ShowOtherSourceEntries { get; }

            public bool ShowErrors { get; }

            public bool ShowWarnings { get; }

            public bool ShowMessages { get; }
        }

        private sealed class ErrorTableDataSink : ITableDataSink
        {
            private readonly ErrorAdornmentController _owner;
            private readonly List<ITableEntry> _entries = new List<ITableEntry>();
            private readonly List<ITableEntriesSnapshot> _snapshots = new List<ITableEntriesSnapshot>();
            private readonly List<ITableEntriesSnapshotFactory> _factories = new List<ITableEntriesSnapshotFactory>();

            // Inputs: owning controller.
            // Processing: stores Error List backend data supplied by table data sources so the editor can
            // render build diagnostics without requiring the Error List tool window to be open.
            // Return behavior: constructors do not return a value.
            public ErrorTableDataSink(ErrorAdornmentController owner)
            {
                _owner = owner;
            }

            public bool IsStable { get; set; } = true;

            public void AddEntries(IReadOnlyList<ITableEntry> newEntries, bool removeAllEntries)
            {
                lock (_owner._errorTableGate)
                {
                    if (removeAllEntries)
                    {
                        _entries.Clear();
                    }

                    if (newEntries != null)
                    {
                        _entries.AddRange(newEntries);
                    }
                }

                _owner.OnErrorTableDataChanged();
            }

            public void RemoveEntries(IReadOnlyList<ITableEntry> oldEntries)
            {
                lock (_owner._errorTableGate)
                {
                    RemoveAll(_entries, oldEntries);
                }

                _owner.OnErrorTableDataChanged();
            }

            public void ReplaceEntries(IReadOnlyList<ITableEntry> oldEntries, IReadOnlyList<ITableEntry> newEntries)
            {
                lock (_owner._errorTableGate)
                {
                    RemoveAll(_entries, oldEntries);
                    if (newEntries != null)
                    {
                        _entries.AddRange(newEntries);
                    }
                }

                _owner.OnErrorTableDataChanged();
            }

            public void RemoveAllEntries()
            {
                lock (_owner._errorTableGate)
                {
                    _entries.Clear();
                }

                _owner.OnErrorTableDataChanged();
            }

            public void AddSnapshot(ITableEntriesSnapshot newSnapshot, bool removeAllSnapshots)
            {
                lock (_owner._errorTableGate)
                {
                    if (removeAllSnapshots)
                    {
                        _snapshots.Clear();
                    }

                    if (newSnapshot != null)
                    {
                        _snapshots.Add(newSnapshot);
                    }
                }

                _owner.OnErrorTableDataChanged();
            }

            public void RemoveSnapshot(ITableEntriesSnapshot oldSnapshot)
            {
                lock (_owner._errorTableGate)
                {
                    _snapshots.Remove(oldSnapshot);
                }

                _owner.OnErrorTableDataChanged();
            }

            public void RemoveAllSnapshots()
            {
                lock (_owner._errorTableGate)
                {
                    _snapshots.Clear();
                }

                _owner.OnErrorTableDataChanged();
            }

            public void ReplaceSnapshot(ITableEntriesSnapshot oldSnapshot, ITableEntriesSnapshot newSnapshot)
            {
                lock (_owner._errorTableGate)
                {
                    _snapshots.Remove(oldSnapshot);
                    if (newSnapshot != null)
                    {
                        _snapshots.Add(newSnapshot);
                    }
                }

                _owner.OnErrorTableDataChanged();
            }

            public void AddFactory(ITableEntriesSnapshotFactory newFactory, bool removeAllFactories)
            {
                lock (_owner._errorTableGate)
                {
                    if (removeAllFactories)
                    {
                        _factories.Clear();
                    }

                    if (newFactory != null)
                    {
                        _factories.Add(newFactory);
                    }
                }

                _owner.OnErrorTableDataChanged();
            }

            public void RemoveFactory(ITableEntriesSnapshotFactory oldFactory)
            {
                lock (_owner._errorTableGate)
                {
                    _factories.Remove(oldFactory);
                }

                _owner.OnErrorTableDataChanged();
            }

            public void ReplaceFactory(ITableEntriesSnapshotFactory oldFactory, ITableEntriesSnapshotFactory newFactory)
            {
                lock (_owner._errorTableGate)
                {
                    _factories.Remove(oldFactory);
                    if (newFactory != null)
                    {
                        _factories.Add(newFactory);
                    }
                }

                _owner.OnErrorTableDataChanged();
            }

            public void FactorySnapshotChanged(ITableEntriesSnapshotFactory factory)
            {
                _owner.OnErrorTableDataChanged();
            }

            public void RemoveAllFactories()
            {
                lock (_owner._errorTableGate)
                {
                    _factories.Clear();
                }

                _owner.OnErrorTableDataChanged();
            }

            public List<ITableEntriesSnapshot> GetSnapshots()
            {
                var result = new List<ITableEntriesSnapshot>();
                result.AddRange(_snapshots);

                foreach (ITableEntriesSnapshotFactory factory in _factories)
                {
                    if (factory == null)
                    {
                        continue;
                    }

                    try
                    {
                        ITableEntriesSnapshot snapshot = factory.GetCurrentSnapshot();
                        if (snapshot != null)
                        {
                            result.Add(snapshot);
                        }
                    }
                    catch
                    {
                        // Ignore stale factories; the next Error List update may provide a new snapshot.
                    }
                }

                if (_entries.Count > 0)
                {
                    result.Add(new TableEntryListSnapshot(_entries.ToArray()));
                }

                return result;
            }

            public void Clear()
            {
                _entries.Clear();
                _snapshots.Clear();
                _factories.Clear();
            }

            private static void RemoveAll<T>(ICollection<T> target, IReadOnlyList<T> items)
            {
                if (target == null || items == null)
                {
                    return;
                }

                foreach (T item in items)
                {
                    target.Remove(item);
                }
            }
        }

        private sealed class TableEntryListSnapshot : ITableEntriesSnapshot
        {
            private readonly ITableEntry[] _entries;

            // Inputs: immutable copy of table entries supplied directly to ITableDataSink.
            // Processing: adapts entry lists to ITableEntriesSnapshot so the rendering code can use one
            // column-reading path for snapshots, factories, and direct entries.
            // Return behavior: constructors do not return a value.
            public TableEntryListSnapshot(ITableEntry[] entries)
            {
                _entries = entries ?? new ITableEntry[0];
            }

            public int Count => _entries.Length;

            public int VersionNumber => 0;

            public void StartCaching()
            {
                // Direct entry arrays are already materialized; no caching work is required.
            }

            public void StopCaching()
            {
                // Direct entry arrays are already materialized; no caching cleanup is required.
            }

            public void Dispose()
            {
                // Direct entry arrays are owned by the data source; this adapter has no resources to free.
            }

            public bool TryGetValue(int index, string keyName, out object content)
            {
                content = null;
                return index >= 0 &&
                    index < _entries.Length &&
                    _entries[index] != null &&
                    _entries[index].TryGetValue(keyName, out content);
            }

            public int IndexOf(int currentIndex, ITableEntriesSnapshot newSnapshot)
            {
                return -1;
            }
        }

        private sealed class DiagnosticEntry
        {
            private const int CollapsedMessageLength = 120;
            private static readonly char[] CodeSeparators = { ':', '：' };

            public DiagnosticEntry(ErrorSeverity severity, string message)
            {
                Severity = severity;
                Code = string.Empty;
                Description = message;

                int separator = message.IndexOfAny(CodeSeparators);
                if (separator > 0)
                {
                    string prefix = message.Substring(0, separator).TrimEnd();
                    if ((IsLikelyDiagnosticCodeOnly(prefix) && CountDigits(prefix) >= 2) || IsCppLintCode(prefix))
                    {
                        int start = separator + 1;
                        // VS can supply a leading colon in the description as well as after the code.
                        while (start < message.Length &&
                            (message[start] == ':' || message[start] == '：' || char.IsWhiteSpace(message[start])))
                        {
                            start++;
                        }

                        if (start < message.Length)
                        {
                            Code = prefix;
                            Description = message.Substring(start);
                        }
                    }
                }

                Message = Code.Length == 0 ? message : Code + ": " + Description;
            }

            public ErrorSeverity Severity { get; }

            public string Message { get; }

            public string Code { get; }

            public string Description { get; }

            private static bool IsCppLintCode(string value)
            {
                if (value.Length <= 4 || !value.StartsWith("lnt-", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                for (int i = 4; i < value.Length; i++)
                {
                    if (!char.IsLetterOrDigit(value[i]) && value[i] != '-')
                    {
                        return false;
                    }
                }

                return true;
            }

            public bool IsMultiLine => Message.IndexOf('\n') >= 0;

            public bool IsCollapsedMessageAbbreviated => IsCollapsedMessageAbbreviatedCore(Message);

            public string GetDisplayMessage(bool expanded)
            {
                if (expanded)
                {
                    return Message;
                }

                return CollapseMessageToSingleLine(Message);
            }

            private static string CollapseMessageToSingleLine(string message)
            {
                if (string.IsNullOrWhiteSpace(message))
                {
                    return string.Empty;
                }

                string singleLine = message;
                int newLineIndex = singleLine.IndexOf('\n');
                bool hadMoreLines = newLineIndex >= 0;
                if (hadMoreLines)
                {
                    singleLine = singleLine.Substring(0, newLineIndex);
                }

                singleLine = singleLine.Trim();
                if (singleLine.Length > CollapsedMessageLength)
                {
                    singleLine = singleLine.Substring(0, CollapsedMessageLength).TrimEnd() + "...";
                    hadMoreLines = true;
                }

                if (hadMoreLines && singleLine.Length > 0 && !singleLine.EndsWith("...", StringComparison.Ordinal))
                {
                    singleLine += " ...";
                }

                return singleLine;
            }

            private static bool IsCollapsedMessageAbbreviatedCore(string message)
            {
                if (string.IsNullOrWhiteSpace(message))
                {
                    return false;
                }

                string singleLine = message;
                int newLineIndex = singleLine.IndexOf('\n');
                if (newLineIndex >= 0)
                {
                    return true;
                }

                singleLine = singleLine.Trim();
                return singleLine.Length > CollapsedMessageLength;
            }
        }

        private sealed class LineDiagnosticInfo
        {
            private const int MaxTrackedDiagnostics = 16;

            private readonly List<DiagnosticEntry> _diagnostics = new List<DiagnosticEntry>();

            public ErrorSeverity HighestSeverity { get; private set; } = ErrorSeverity.Hint;

            public IReadOnlyList<DiagnosticEntry> Diagnostics => _diagnostics;

            // Buffer position of the squiggle this line belongs to (-1 when only Error List build items,
            // which have no editor span, contributed the diagnostic). Used to anchor VS Quick Info.
            public int TriggerPosition { get; private set; } = -1;

            public void SetTriggerPositionIfUnset(int position)
            {
                if (TriggerPosition < 0 && position >= 0)
                {
                    TriggerPosition = position;
                }
            }

            public void AddDiagnostic(ErrorSeverity severity, string message)
            {
                if (severity > HighestSeverity)
                {
                    HighestSeverity = severity;
                }

                string normalizedMessage = string.IsNullOrWhiteSpace(message)
                    ? GetFallbackMessage(severity)
                    : message.Trim();

                var diagnostic = new DiagnosticEntry(severity, normalizedMessage);
                for (int i = 0; i < _diagnostics.Count; i++)
                {
                    DiagnosticEntry existing = _diagnostics[i];
                    if (existing.Severity != severity ||
                        !string.Equals(existing.Description, diagnostic.Description, StringComparison.Ordinal) ||
                        (existing.Code.Length > 0 && diagnostic.Code.Length > 0 &&
                            !string.Equals(existing.Code, diagnostic.Code, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    if (existing.Code.Length == 0 && diagnostic.Code.Length > 0)
                    {
                        _diagnostics[i] = diagnostic;
                    }

                    return;
                }

                if (_diagnostics.Count >= MaxTrackedDiagnostics)
                {
                    return;
                }

                _diagnostics.Add(diagnostic);
            }

            private static string GetFallbackMessage(ErrorSeverity severity)
            {
                switch (severity)
                {
                    case ErrorSeverity.Warning:
                        return "warning";
                    case ErrorSeverity.Hint:
                        return "hint";
                    default:
                        return "error";
                }
            }
        }

        private enum ErrorSeverity
        {
            Hint = 0,
            Warning = 1,
            Error = 2
        }

        private enum ErrorListSourceKind
        {
            Other = 0,
            Build = 1
        }
    }

    internal sealed class ErrLensLineTransformSource : ILineTransformSource, IDisposable
    {
        private static readonly LineTransform DefaultTransform = new LineTransform(0.0, 0.0, 1.0);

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
            double messageBottomSpace = _viewState.GetMessageBottomSpace(line.Start.Snapshot, lineNumber);
            if (messageBottomSpace > 0.01)
            {
                return new LineTransform(0.0, messageBottomSpace, 1.0);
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
        public const double MinimumMessageRowHeight = 16.0;

        private readonly object _gate = new object();

        private Dictionary<int, double> _lineBottomSpaces = new Dictionary<int, double>();
        private HashSet<string> _expandableMessageKeys = new HashSet<string>(StringComparer.Ordinal);
        private HashSet<string> _expandedMessageKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<int> _revealedLines = new HashSet<int>();

        public bool UpdateMessageLayouts(ITextSnapshot snapshot, Dictionary<int, double> lineBottomSpaces, HashSet<string> expandableMessageKeys)
        {
            if (snapshot == null)
            {
                return false;
            }

            if (lineBottomSpaces == null)
            {
                lineBottomSpaces = new Dictionary<int, double>();
            }

            if (expandableMessageKeys == null)
            {
                expandableMessageKeys = new HashSet<string>(StringComparer.Ordinal);
            }

            lock (_gate)
            {
                bool bottomSpacesChanged = !AreBottomSpaceMapsEqual(_lineBottomSpaces, lineBottomSpaces);
                bool expandableKeysChanged = !_expandableMessageKeys.SetEquals(expandableMessageKeys);
                if (expandableKeysChanged)
                {
                    _expandableMessageKeys = new HashSet<string>(expandableMessageKeys, StringComparer.Ordinal);
                    _expandedMessageKeys.IntersectWith(_expandableMessageKeys);
                }

                if (!bottomSpacesChanged)
                {
                    return false;
                }

                _lineBottomSpaces = new Dictionary<int, double>(lineBottomSpaces);
            }

            return true;
        }

        public bool IsMessageExpanded(string expansionKey)
        {
            lock (_gate)
            {
                return !string.IsNullOrWhiteSpace(expansionKey) && _expandedMessageKeys.Contains(expansionKey);
            }
        }

        public bool ToggleMessageExpanded(string expansionKey)
        {
            lock (_gate)
            {
                if (string.IsNullOrWhiteSpace(expansionKey) || !_expandableMessageKeys.Contains(expansionKey))
                {
                    return false;
                }

                if (_expandedMessageKeys.Contains(expansionKey))
                {
                    _expandedMessageKeys.Remove(expansionKey);
                }
                else
                {
                    _expandedMessageKeys.Add(expansionKey);
                }

                return true;
            }
        }

        public bool ShouldRenderMessageBelow(ITextSnapshot snapshot, int lineNumber)
        {
            return GetMessageBottomSpace(snapshot, lineNumber) > 0.01;
        }

        // Inputs: a snapshot line number.
        // Processing: reports whether the user clicked this line's indicator dot to reveal it while
        // messages are globally hidden.
        // Return behavior: true when the line should render full badges despite the hidden state.
        public bool IsLineRevealed(int lineNumber)
        {
            lock (_gate)
            {
                return _revealedLines.Contains(lineNumber);
            }
        }

        // Inputs: a snapshot line number whose indicator dot was clicked.
        // Processing: adds the line to the revealed set.
        // Return behavior: true when newly revealed; false if it was already revealed.
        public bool RevealLine(int lineNumber)
        {
            lock (_gate)
            {
                return _revealedLines.Add(lineNumber);
            }
        }

        // Inputs: none.
        // Processing: drops all per-line reveals, used whenever the global visibility toggle flips.
        // Return behavior: true when something was cleared; false when the set was already empty.
        public bool ClearRevealedLines()
        {
            lock (_gate)
            {
                if (_revealedLines.Count == 0)
                {
                    return false;
                }

                _revealedLines.Clear();
                return true;
            }
        }

        public double GetMessageBottomSpace(ITextSnapshot snapshot, int lineNumber)
        {
            lock (_gate)
            {
                return _lineBottomSpaces.TryGetValue(lineNumber, out double value) ? value : 0.0;
            }
        }

        private static bool AreBottomSpaceMapsEqual(Dictionary<int, double> left, Dictionary<int, double> right)
        {
            if (left == right)
            {
                return true;
            }

            if (left == null || right == null || left.Count != right.Count)
            {
                return false;
            }

            foreach (KeyValuePair<int, double> pair in left)
            {
                if (!right.TryGetValue(pair.Key, out double rightValue) || !AreClose(pair.Value, rightValue))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool AreClose(double left, double right)
        {
            return Math.Abs(left - right) < 0.1;
        }
    }
}
