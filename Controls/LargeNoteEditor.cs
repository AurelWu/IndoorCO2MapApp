using IndoorCO2MapAppV2.ExtensionMethods;
using IndoorCO2MapAppV2.Resources.Strings;
using Microsoft.Maui.Controls;

namespace IndoorCO2MapAppV2.Controls
{
    /// <summary>
    /// Large editor for long recording notes, opened from the note card's "Expand" link. It
    /// covers the measurement page's content, keeps its text box above the keyboard and
    /// scrolls inside itself, so a long note stays readable and Done stays in view. Enter
    /// always adds a line break here (Done closes it), regardless of the Enter-key setting
    /// that governs the small field.
    ///
    /// An overlay rather than a pushed page: leaving the measurement page would run its
    /// OnAppearing again on return, which resets the chart and trim slider.
    /// The host mirrors <see cref="TextChanged"/> into its inline note field, which persists it.
    /// </summary>
    public class LargeNoteEditor : ContentView
    {
        private readonly Editor _editor;

        public event EventHandler<TextChangedEventArgs>? TextChanged;

        public bool IsOpen => IsVisible;

        public LargeNoteEditor()
        {
            IsVisible = false;
            // Pad the bottom by the keyboard height while it's shown, so the text box ends
            // above it instead of underneath.
            SafeAreaEdges = new SafeAreaEdges(
                SafeAreaRegions.None, SafeAreaRegions.None, SafeAreaRegions.None, SafeAreaRegions.SoftInput);
            this.SetAppThemeColor(BackgroundColorProperty, Res<Color>("White"), Res<Color>("OffBlack"));

            var title = new Label
            {
                Text = Localisation.RecordingCustomNoteLabelText,
                VerticalOptions = LayoutOptions.Center,
            };
            title.SetDynamicResource(StyleProperty, "SectionLabelStyle");

            var done = new Button { Text = Localisation.RecordingNoteDone };
            done.SetDynamicResource(StyleProperty, "SecondaryButtonStyle");
            done.Clicked += (_, _) => Close();

            _editor = new Editor
            {
                AutoSize = EditorAutoSizeOption.Disabled,
                MaxLength = RecordingNoteEditor.MaxNoteLength,
                Keyboard = Keyboard.Text,
                Placeholder = Localisation.RecordingCustomNotPlaceholderText,
            };
            _editor.SetAppThemeColor(BackgroundColorProperty, Res<Color>("InputBackground"), Res<Color>("InputBackgroundDark"));
            _editor.TextChanged += (_, e) => { if (IsVisible) TextChanged?.Invoke(this, e); };

            var header = new Grid
            {
                ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
            };
            header.Add(title, 0);
            header.Add(done, 1);

            var root = new Grid
            {
                RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star) },
                RowSpacing = 10,
                Padding = new Thickness(16, 12, 16, 12),
            };
            root.Add(header, 0, 0);
            root.Add(_editor, 0, 1);

            // Swallow taps on the empty parts, so they can't reach the page's buttons underneath.
            root.GestureRecognizers.Add(new TapGestureRecognizer());

            Content = root;
        }

        public void Open(string? text)
        {
            _editor.Text = text ?? "";
            IsVisible = true;
            // Focus once the overlay has been laid out, otherwise the keyboard may not appear.
            Dispatcher.Dispatch(() =>
            {
                _editor.Focus();
                _editor.CursorPosition = _editor.Text?.Length ?? 0;
            });
        }

        public void Close()
        {
            if (!IsVisible) return;
            _editor.Unfocus();
            _editor.HideSoftInputAsync(CancellationToken.None).SafeFireAndForget("LargeNoteEditor|Close");
            IsVisible = false;
        }

        private static T? Res<T>(string key) where T : class =>
            Application.Current?.Resources.TryGetValue(key, out var value) == true ? value as T : null;
    }
}
