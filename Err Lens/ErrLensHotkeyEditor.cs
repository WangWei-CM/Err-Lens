using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Design;
using System.Windows.Forms;
using System.Windows.Input;
using KeyConverter = System.Windows.Input.KeyConverter;

namespace Err_Lens
{
    // Inputs: the options-grid cell for the toggle hotkey string.
    // Processing: shows a modal capture dialog (the "..." button) that records the next key chord the
    // user presses, instead of requiring them to hand-type a string for ParseHotkey to interpret.
    // Return behavior: returns the captured chord string, or the previous value when cancelled.
    internal sealed class HotkeyUITypeEditor : UITypeEditor
    {
        public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext context)
        {
            return UITypeEditorEditStyle.Modal;
        }

        public override object EditValue(ITypeDescriptorContext context, IServiceProvider provider, object value)
        {
            using (var dialog = new HotkeyCaptureForm(value as string))
            {
                return dialog.ShowDialog() == DialogResult.OK ? dialog.Hotkey : value;
            }
        }
    }

    // Inputs: keyboard events while the dialog is open.
    // Processing: the first non-modifier key press (combined with the held modifiers) is converted to a
    // canonical chord string via the same WPF KeyConverter that ParseHotkey reads back, so capture and
    // parsing round-trip exactly. Esc cancels; Delete/Backspace clears the hotkey (disables it).
    // Return behavior: exposes the captured chord through Hotkey and closes with DialogResult.OK.
    internal sealed class HotkeyCaptureForm : Form
    {
        private readonly Label _preview;
        private string _hotkey;

        public HotkeyCaptureForm(string current)
        {
            _hotkey = current ?? string.Empty;

            bool zh = ErrLensUiLanguage.IsChinese;
            Text = zh ? "设置快捷键" : "Set Hotkey";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(380, 150);
            KeyPreview = true;

            var instructions = new Label
            {
                AutoSize = false,
                Location = new Point(16, 14),
                Size = new Size(348, 56),
                Text = zh
                    ? "请按下要使用的组合键。\nDelete / 退格：清除（禁用）。Esc：取消。"
                    : "Press the key combination you want to use.\nDelete / Backspace: clear (disable).  Esc: cancel."
            };

            _preview = new Label
            {
                AutoSize = false,
                BorderStyle = BorderStyle.FixedSingle,
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(16, 78),
                Size = new Size(348, 32),
                Font = new Font(Font.FontFamily, 11f, FontStyle.Bold)
            };

            var hint = new Label
            {
                AutoSize = false,
                ForeColor = SystemColors.GrayText,
                Location = new Point(16, 116),
                Size = new Size(348, 22),
                TextAlign = ContentAlignment.MiddleCenter,
                Text = zh ? "（按下任意按键即可保存）" : "(Press any key to save)"
            };

            Controls.Add(instructions);
            Controls.Add(_preview);
            Controls.Add(hint);

            UpdatePreview();
        }

        public string Hotkey => _hotkey;

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys keyCode = keyData & Keys.KeyCode;

            if (keyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return true;
            }

            if (keyCode == Keys.Back || keyCode == Keys.Delete)
            {
                _hotkey = string.Empty;
                DialogResult = DialogResult.OK;
                Close();
                return true;
            }

            if (IsModifierKey(keyCode))
            {
                return base.ProcessCmdKey(ref msg, keyData);
            }

            Key wpfKey = KeyInterop.KeyFromVirtualKey((int)keyCode);
            if (wpfKey == Key.None)
            {
                return base.ProcessCmdKey(ref msg, keyData);
            }

            string chord = BuildChord(keyData, wpfKey);
            if (chord != null)
            {
                _hotkey = chord;
                DialogResult = DialogResult.OK;
                Close();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void UpdatePreview()
        {
            bool zh = ErrLensUiLanguage.IsChinese;
            _preview.Text = string.IsNullOrWhiteSpace(_hotkey)
                ? (zh ? "（无 / 已禁用）" : "(None / disabled)")
                : _hotkey;
        }

        private static bool IsModifierKey(Keys keyCode)
        {
            return keyCode == Keys.ControlKey
                || keyCode == Keys.ShiftKey
                || keyCode == Keys.Menu
                || keyCode == Keys.LWin
                || keyCode == Keys.RWin;
        }

        private static string BuildChord(Keys keyData, Key wpfKey)
        {
            var parts = new List<string>();
            if ((keyData & Keys.Control) == Keys.Control)
            {
                parts.Add("Ctrl");
            }

            if ((keyData & Keys.Alt) == Keys.Alt)
            {
                parts.Add("Alt");
            }

            if ((keyData & Keys.Shift) == Keys.Shift)
            {
                parts.Add("Shift");
            }

            string keyName;
            try
            {
                keyName = new KeyConverter().ConvertToInvariantString(wpfKey);
            }
            catch
            {
                keyName = null;
            }

            if (string.IsNullOrEmpty(keyName))
            {
                return null;
            }

            parts.Add(keyName);
            return string.Join("+", parts);
        }
    }
}
