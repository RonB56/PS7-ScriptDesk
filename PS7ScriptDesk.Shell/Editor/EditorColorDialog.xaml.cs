using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PS7ScriptDesk.Shell.Editor
{
    internal partial class EditorColorDialog : Window
    {
        private readonly Action<string, string> _showValidationMessage;
        private string? _result;

        internal EditorColorDialog(
            Window owner,
            string title,
            string instruction,
            Color initialColor,
            Action<string, string> showValidationMessage)
        {
            InitializeComponent();
            Owner = owner;
            Title = title;
            InstructionText.Text = instruction;
            _showValidationMessage = showValidationMessage;
            ColorHexTextBox.Text = EditorColorUtilities.FormatColorHex(initialColor);
            ColorPreviewBorder.Background = EditorColorUtilities.CreateFrozenBrush(initialColor);
            Loaded += (_, _) =>
            {
                ColorHexTextBox.SelectAll();
                ColorHexTextBox.Focus();
            };
        }

        internal static string? Prompt(
            Window owner,
            string title,
            string instruction,
            Color initialColor,
            Action<string, string> showValidationMessage)
        {
            var dialog = new EditorColorDialog(owner, title, instruction, initialColor, showValidationMessage);
            return dialog.ShowDialog() == true ? dialog._result : null;
        }

        private void ColorHexTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (EditorColorUtilities.TryNormalizeHexColor(ColorHexTextBox.Text, out var normalizedHex) &&
                EditorColorUtilities.TryParseHexColor(normalizedHex, out var parsedColor))
            {
                ColorPreviewBorder.Background = EditorColorUtilities.CreateFrozenBrush(parsedColor);
            }
        }

        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!EditorColorUtilities.TryNormalizeHexColor(ColorHexTextBox.Text, out var normalizedHex))
            {
                _showValidationMessage("Invalid Color", "Please enter a valid color in #RRGGBB format. Example: #0F4C81");
                ColorHexTextBox.Focus();
                ColorHexTextBox.SelectAll();
                return;
            }

            _result = normalizedHex;
            DialogResult = true;
        }
    }
}
