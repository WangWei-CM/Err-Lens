using System;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Adornments;

namespace Err_Lens
{
    [Export(typeof(IViewTaggerProvider))]
    [ContentType("text")] // apply to text content types
    [ContentType("code")] // apply to code content types)]
    [ContentType("any")] // apply to code content types)]
    [TagType(typeof(ClassificationTag))]
    internal sealed class ErrorTaggerProvider : IViewTaggerProvider
    {
        [Import]
        internal IClassificationTypeRegistryService ClassificationRegistry = null;
        [Import]
        internal IViewTagAggregatorFactoryService AggregatorFactory = null;

        public ITagger<T> CreateTagger<T>(ITextView textView, ITextBuffer buffer) where T : ITag
        {
            // only attach to top buffer
            if (textView.TextBuffer != buffer)
                return null;
            var errorType = ClassificationRegistry.GetClassificationType(ClassificationTypes.Error);
            var warningType = ClassificationRegistry.GetClassificationType(ClassificationTypes.Warning);

            // create aggregator for the view (aggregator API here expects the view)
            var aggregator = AggregatorFactory.CreateTagAggregator<IErrorTag>(textView);
            // pass the buffer to the tagger so it can use the current snapshot when raising events
            var tagger = new ErrorTagger(aggregator, errorType, warningType, buffer);
            return tagger as ITagger<T>;
        }
    }
}
