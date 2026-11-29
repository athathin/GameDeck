using System.Windows;
using System.Windows.Input;
using GameDeck.Services;

namespace GameDeck.Views;

/// <summary>
/// "Which launchers' games should GameDeck show?": after the first scan, and when a scan finds games of a launcher that wasn't
/// asked about before. Every launcher starts ticked; the ones left unticked are <see cref="Hidden"/>. Closing the window
/// (Esc, X) is the same as Done.
/// </summary>
public partial class LauncherChoiceDialog : Window
{
    private readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The launchers the user unticked.</summary>
    public IReadOnlySet<string> Hidden => _hidden;

    public LauncherChoiceDialog(IReadOnlyList<(string Source, int Games)> launchers, bool firstScan)
    {
        InitializeComponent();
        TitleBarStyler.Apply(this);

        if (firstScan)
        {
            Heading.Text = "Which launchers' games should GameDeck show?";
            Intro.Text = "GameDeck found games from these launchers on this PC. Turn off the ones you don't want in your library.";
        }
        else
        {
            Heading.Text = launchers.Count == 1
                ? $"GameDeck found games from {Launchers.DisplayName(launchers[0].Source)}"
                : "GameDeck found games from new launchers";
            Intro.Text = launchers.Count == 1
                ? "They're in your library now. Turn it off if you don't want them there."
                : "They're in your library now. Turn off the ones you don't want there.";
        }

        foreach (var (source, games) in launchers)
        {
            var chosen = source;
            LauncherList.Children.Add(LauncherRows.Switch(chosen, games, true, on =>
            {
                if (on) _hidden.Remove(chosen); else _hidden.Add(chosen);
            }));
        }

        Loaded += (_, _) => DoneButton.Focus();
    }

    private void DoneButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Close();
    }
}
