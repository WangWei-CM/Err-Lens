using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Err_Lens
{
    internal static class ErrLensAdornmentLayers
    {
        public const string ErrorLineLayer = "ErrLens.ErrorLineLayer";
        public const string ErrorMessageLayer = "ErrLens.ErrorMessageLayer";
    }

    internal static class ErrLensAdornmentLayerDefinitions
    {
        [Export(typeof(AdornmentLayerDefinition))]
        [Name(ErrLensAdornmentLayers.ErrorLineLayer)]
        [Order(After = PredefinedAdornmentLayers.Selection, Before = PredefinedAdornmentLayers.Text)]
        internal static AdornmentLayerDefinition ErrorLineLayerDefinition = null;

        [Export(typeof(AdornmentLayerDefinition))]
        [Name(ErrLensAdornmentLayers.ErrorMessageLayer)]
        [Order(After = PredefinedAdornmentLayers.Text, Before = PredefinedAdornmentLayers.Caret)]
        internal static AdornmentLayerDefinition ErrorMessageLayerDefinition = null;
    }
}
