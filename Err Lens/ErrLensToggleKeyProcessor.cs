using System.ComponentModel.Composition;
using System.Windows.Input;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Err_Lens
{
    // Inputs: editor text views as they are created by Visual Studio.
    // Processing: attaches a single key processor per view that watches for the user-configured
    // toggle hotkey (Tools > Options > Err Lens > Shortcuts) and flips Err Lens visibility.
    // Return behavior: returns the cached per-view key processor instance.
    [Export(typeof(IKeyProcessorProvider))]
    [Name("ErrLens.ToggleKeyProcessor")]
    [Order(Before = "DefaultKeyProcessor")]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.Interactive)]
    internal sealed class ErrLensToggleKeyProcessorProvider : IKeyProcessorProvider
    {
        public KeyProcessor GetAssociatedProcessor(IWpfTextView wpfTextView)
        {
            return wpfTextView.Properties.GetOrCreateSingletonProperty(() => new ErrLensToggleKeyProcessor());
        }
    }

    internal sealed class ErrLensToggleKeyProcessor : KeyProcessor
    {
        // Inputs: raw key-down events from the WPF editor input chain.
        // Processing: resolves the effective key (Alt chords arrive as Key.System with the real key in
        // SystemKey) and compares it against the configured hotkey; on a match it toggles all Err Lens
        // adornments on or off and marks the event handled so the keystroke is not processed further.
        // Return behavior: no value is returned; handling is signaled via args.Handled.
        public override void KeyDown(KeyEventArgs args)
        {
            Key key = args.Key == Key.System ? args.SystemKey : args.Key;
            ModifierKeys modifiers = args.KeyboardDevice.Modifiers;

            if (ErrLensRuntimeOptions.MatchesToggleHotkey(key, modifiers))
            {
                ErrLensRuntimeOptions.ToggleMessagesVisible();
                args.Handled = true;
                return;
            }

            base.KeyDown(args);
        }
    }
}
