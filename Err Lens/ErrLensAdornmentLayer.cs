using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Err_Lens
{
    [Export(typeof(AdornmentLayerDefinition))]
    [Name("ErrLensErrorAdornmentLayer")]
    [Order(After = PredefinedAdornmentLayers.Selection, Before = PredefinedAdornmentLayers.Text)]
    internal sealed class ErrLensAdornmentLayerDefinition
    {
    }
}
