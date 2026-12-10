using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;

namespace LocalMcp.App.Features.About;

/// <summary>One row of the About page's Contributors list: the login as a link to the profile and the count.</summary>
internal sealed class ContributorItem
{
    internal ContributorItem(Contributor contributor, AboutViewModel page)
    {
        ArgumentNullException.ThrowIfNull(contributor);
        ArgumentNullException.ThrowIfNull(page);
        Login = contributor.Login;
        Profile = contributor.Profile;
        Contributions = contributor.Contributions;
        ContributionsText = contributor.Contributions == 1
            ? T.Get("About.ContributionsOne")
            : T.Format("About.ContributionsMany", contributor.Contributions);
        LinkName = T.Format("About.ProfileLink", contributor.Login);
        OpenCommand = new RelayCommand(() => page.TryOpen(Profile));
    }

    /// <summary>GitHub user name.</summary>
    public string Login { get; }

    /// <summary>The GitHub profile, shown as the link's tooltip.</summary>
    public Uri Profile { get; }

    /// <summary>Commits counted by GitHub.</summary>
    public int Contributions { get; }

    /// <summary>"12 contributions".</summary>
    public string ContributionsText { get; }

    /// <summary>The link's name for screen readers.</summary>
    public string LinkName { get; }

    /// <summary>Opens the profile in the browser.</summary>
    public ICommand OpenCommand { get; }
}
