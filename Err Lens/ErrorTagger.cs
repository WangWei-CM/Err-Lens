using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;

namespace Err_Lens
{
    // A simple tagger that listens to the error list via IErrorTag is complex to wire up.
    // As a simpler approach for this example, we'll poll the buffer's diagnostic tags via TagAggregator if available.

    internal sealed class ErrorTagger : ITagger<ClassificationTag>, IDisposable
    {
        private readonly ITagAggregator<IErrorTag> _aggregator;
        private readonly IClassificationType _errorType;
        private readonly IClassificationType _warningType;
        private readonly ITextBuffer _buffer;

        public event EventHandler<SnapshotSpanEventArgs> TagsChanged;

        public ErrorTagger(ITagAggregator<IErrorTag> aggregator, IClassificationType errorType, IClassificationType warningType, ITextBuffer buffer)
        {
            _aggregator = aggregator;
            _errorType = errorType;
            _warningType = warningType;
            _buffer = buffer;

            _aggregator.TagsChanged += Aggregator_TagsChanged;
        }

        private void Aggregator_TagsChanged(object sender, TagsChangedEventArgs e)
        {
            // Forward the change to classification consumers using the buffer's current snapshot
            var snap = _buffer.CurrentSnapshot;
            TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snap, 0, snap.Length)));
        }

        public IEnumerable<ITagSpan<ClassificationTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans == null || spans.Count == 0)
                yield break;

            // target snapshot is the snapshot requested by the consumer
            var targetSnapshot = spans[0].Snapshot;

            foreach (var tagSpan in _aggregator.GetTags(spans))
            {
                var errorTag = tagSpan.Tag;
                // Map the aggregator span into the target snapshot
                var mapped = tagSpan.Span.GetSpans(targetSnapshot);
                if (mapped == null || mapped.Count == 0)
                    continue;
                var errorSpan = mapped[0];

                // Map severity: Error -> red, Warning -> yellow. IErrorTag doesn't expose severity directly,
                // but it may be an ErrorType string. We'll treat any "warning" in errorTag.ErrorType as warning.
                var errorTypeStr = errorTag.ErrorType ?? string.Empty;
                var classification = errorTypeStr.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0 ? _warningType : _errorType;

                // Expand to full line(s)
                var startLine = errorSpan.Start.GetContainingLine();
                var endLine = (errorSpan.End == errorSpan.Snapshot.Length) ? errorSpan.Snapshot.GetLineFromPosition(errorSpan.End - 1) : errorSpan.End.GetContainingLine();
                var fullSpan = new SnapshotSpan(startLine.Start, endLine.End);

                yield return new TagSpan<ClassificationTag>(fullSpan, new ClassificationTag(classification));
            }
        }

        public void Dispose()
        {
            _aggregator.TagsChanged -= Aggregator_TagsChanged;
            _aggregator.Dispose();
        }
    }
}
