using System.ComponentModel.Composition;
using System.Windows.Media;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;

namespace Err_Lens
{
    // Format for error lines (red background)
    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = ClassificationTypes.Error)]
    [Name(ClassificationTypes.Error)]
    [UserVisible(true)]
    [Order(After = Priority.Default)]
    internal sealed class ErrLensErrorFormat : ClassificationFormatDefinition
    {
        public ErrLensErrorFormat( )
        {
            DisplayName = "ErrLens - Error Background";
            BackgroundBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xC0, 0xC0)); // light red/pink
            BackgroundOpacity = 1.0;
            ForegroundColor = Colors.Black;
        }
    }

    // Format for warning lines (yellow background)
    [Export(typeof(EditorFormatDefinition))]
    [ClassificationType(ClassificationTypeNames = ClassificationTypes.Warning)]
    [Name(ClassificationTypes.Warning)]
    [UserVisible(true)]
    [Order(After = Priority.Default)]
    internal sealed class ErrLensWarningFormat : ClassificationFormatDefinition
    {
        public ErrLensWarningFormat()
        {
            DisplayName = "ErrLens - Warning Background";
            BackgroundBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xF8, 0xC0)); // light yellow
            BackgroundOpacity = 1.0;
            ForegroundColor = Colors.Black;
        }
    }
}
