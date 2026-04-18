using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.Text;
using System.IO;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Utilities;

namespace Err_Lens
{
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("code")]
    [ContentType("text")]
    [ContentType("C/C++")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class ErrorAdornmentManager : IWpfTextViewCreationListener
    {
        [Import]
        internal IViewTagAggregatorFactoryService AggregatorFactory = null;

        public void TextViewCreated(IWpfTextView textView)
        {
            System.Diagnostics.Debug.WriteLine("[ErrLens] TextViewCreated for view: " + textView.ToString());
            Logger.Log("TextViewCreated: " + textView.ToString());
            try { System.Windows.MessageBox.Show("ErrLens: TextViewCreated entry", "ErrLens"); } catch { }
            try { Logger.Log("TextViewCreated MsgBox attempted"); } catch { }
            // create a generic tag aggregator to catch IErrorTag and other tag types (e.g. DiagnosticTag used by some languages)
            var aggregator = AggregatorFactory.CreateTagAggregator<ITag>(textView);
            var layer = textView.GetAdornmentLayer("ErrLensErrorAdornmentLayer");
            // keep controller instance in the view properties so it is not GC-collected
            var controller = textView.Properties.GetOrCreateSingletonProperty(() => new AdornmentController(textView, aggregator, layer));
            System.Diagnostics.Debug.WriteLine("[ErrLens] AdornmentController attached: " + (controller != null));
            Logger.Log("AdornmentController attached: " + (controller != null));
        }
        private sealed class AdornmentController : IDisposable
        {
            private readonly IWpfTextView _view;
            private readonly ITagAggregator<ITag> _aggregator;
            private readonly IAdornmentLayer _layer;

            private bool _shownCreatedToast = false;
            private bool _shownAggregatorToast = false;
            private bool _shownLayoutToast = false;
            private bool _shownTagTypeToast = false;

            public AdornmentController(IWpfTextView view, ITagAggregator<ITag> aggregator, IAdornmentLayer layer)
            {
                _view = view;
                _aggregator = aggregator;
                _layer = layer;

                System.Diagnostics.Debug.WriteLine("[ErrLens] AdornmentController created for view: " + view.ToString());
                Logger.Log("AdornmentController created for view: " + view.ToString());
                try
                {
                    if (!_shownCreatedToast)
                    {
                        Logger.ShowToast("ErrLens: AdornmentController created for view.");
                        _shownCreatedToast = true;
                    }
                }
                catch { }

                _aggregator.TagsChanged += Aggregator_TagsChanged;
                _view.LayoutChanged += View_LayoutChanged;

                // initial draw
                RedrawAll();
            }

            private void View_LayoutChanged(object sender, TextViewLayoutChangedEventArgs e)
            {
                System.Diagnostics.Debug.WriteLine("[ErrLens] View_LayoutChanged triggered");
                Logger.Log("View_LayoutChanged triggered");
                try
                {
                    if (!_shownLayoutToast)
                    {
                        Logger.ShowToast("ErrLens: View layout changed.");
                        _shownLayoutToast = true;
                    }
                }
                catch { }
                RedrawAll();
            }

            private void Aggregator_TagsChanged(object sender, TagsChangedEventArgs e)
            {
                System.Diagnostics.Debug.WriteLine("[ErrLens] Aggregator_TagsChanged triggered");
                Logger.Log("Aggregator_TagsChanged triggered");
                try
                {
                    if (!_shownAggregatorToast)
                    {
                        Logger.ShowToast("ErrLens: Aggregator tags changed.");
                        _shownAggregatorToast = true;
                    }
                }
                catch { }
                RedrawAll();
            }

            private void RedrawAll()
            {
                // clear previous adornments
                _layer.RemoveAllAdornments();

                var snapshot = _view.TextSnapshot;
                var list = new List<SnapshotSpan> { new SnapshotSpan(snapshot, 0, snapshot.Length) };
                var whole = new NormalizedSnapshotSpanCollection(list);

                foreach (var tagSpan in _aggregator.GetTags(whole))
                {
                    try
                    {
                        System.Diagnostics.Debug.WriteLine("[ErrLens] Processing tagSpan: " + tagSpan.ToString());
                        Logger.Log("Processing tagSpan: " + tagSpan.ToString());

                        // try to treat known tag types
                        SnapshotSpan span = default(SnapshotSpan);
                        bool foundSpan = false;

                        // If tagSpan.Tag is IErrorTag
                        if (tagSpan.Tag is IErrorTag)
                        {
                            var spans = tagSpan.Span.GetSpans(snapshot);
                            if (spans != null && spans.Count > 0)
                            {
                                span = spans[0];
                                foundSpan = true;
                            }
                        }
                        else
                        {
                            // if the tag has a Span property (e.g., DiagnosticTag often used with SnapshotSpan)
                            var spans = tagSpan.Span.GetSpans(snapshot);
                            if (spans != null && spans.Count > 0)
                            {
                                span = spans[0];
                                foundSpan = true;
                            }
                            // show tag type once for debugging if not IErrorTag
                            try
                            {
                                if (!_shownTagTypeToast)
                                {
                                    var tname = tagSpan.Tag?.GetType().FullName ?? "(null)";
                                    Logger.ShowToast("ErrLens: found tag type: " + tname);
                                    _shownTagTypeToast = true;
                                }
                            }
                            catch { }
                        }

                        if (!foundSpan)
                            continue;

                        // determine severity string if available
                        string errorTypeStr = string.Empty;
                        if (tagSpan.Tag is IErrorTag et)
                            errorTypeStr = et.ErrorType ?? string.Empty;
                        else
                        {
                            // try to reflect DiagnosticTag or other tag types
                            try
                            {
                                var prop = tagSpan.Tag.GetType().GetProperty("Severity");
                                if (prop != null)
                                {
                                    var val = prop.GetValue(tagSpan.Tag);
                                    if (val != null)
                                        errorTypeStr = val.ToString();
                                }
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine("[ErrLens] Reflection severity read failed: " + ex.Message);
                            }
                        }

                        var isWarning = errorTypeStr.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0;

                        // compute line geometry
                        var startLine = span.Start.GetContainingLine();
                        var endLine = (span.End == snapshot.Length) ? snapshot.GetLineFromPosition(span.End - 1) : span.End.GetContainingLine();

                        var startPos = startLine.Start;
                        var endPos = endLine.End;
                        var spanToCover = new SnapshotSpan(startPos, endPos);

                        // get geometry in view by iterating visible lines and checking overlap
                        foreach (var obj in (System.Collections.IEnumerable)_view.TextViewLines)
                        {
                            dynamic line = obj;
                            SnapshotSpan lineSpan = (SnapshotSpan)line.Extent;
                            if (lineSpan.End.Position <= spanToCover.Start.Position || lineSpan.Start.Position >= spanToCover.End.Position)
                                continue;

                            Rect bounds = (Rect)line.Bounds;

                            var brush = isWarning ? new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xF8, 0xC0)) : new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xC0, 0xC0));
                            brush.Freeze();

                            var shape = new System.Windows.Shapes.Rectangle
                            {
                                Width = bounds.Width,
                                Height = bounds.Height,
                                Fill = brush,
                                IsHitTestVisible = false
                            };

                            Canvas.SetLeft(shape, bounds.Left);
                            Canvas.SetTop(shape, bounds.Top);

                            _layer.AddAdornment(AdornmentPositioningBehavior.TextRelative, line.Extent, null, shape, null);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine("[ErrLens] Error processing tagSpan: " + ex.ToString());
                        Logger.Log("Error processing tagSpan: " + ex.ToString());
                    }
                }
            }

            public void Dispose()
            {
                _aggregator.TagsChanged -= Aggregator_TagsChanged;
                _view.LayoutChanged -= View_LayoutChanged;
                _aggregator.Dispose();
            }
        }
    }
}
