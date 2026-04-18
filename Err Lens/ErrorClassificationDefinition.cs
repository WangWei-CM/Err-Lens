using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;

namespace Err_Lens
{
    internal static class ClassificationTypes
    {
        public const string Error = "errLens.error";
        public const string Warning = "errLens.warning";
    }
    internal static class ClassificationExports
    {
        [Export(typeof(ClassificationTypeDefinition))]
        [Name(ClassificationTypes.Error)]
        internal static ClassificationTypeDefinition ErrLensErrorType = null;

        [Export(typeof(ClassificationTypeDefinition))]
        [Name(ClassificationTypes.Warning)]
        internal static ClassificationTypeDefinition ErrLensWarningType = null;
    }
}
