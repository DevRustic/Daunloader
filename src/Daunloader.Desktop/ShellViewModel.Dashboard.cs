// Tracks which dashboard sections are visible and remembers their order.
using Daunloader.Core;

namespace Daunloader.Desktop;

public sealed class DashboardRow(ShellViewModel shell, DashboardSection section)
{
    public DashboardSection Section => section;
    public string Label => section switch
    {
        DashboardSection.Activity => "Download activity",
        DashboardSection.Popular => "Popular games",
        DashboardSection.Calendar => "Release calendar",
        DashboardSection.Recent => "Recent downloads",
        _ => throw new InvalidOperationException()
    };
    public string MoveLabel => $"Move {Label}";
    public bool Available => section is DashboardSection.Activity or DashboardSection.Recent || shell.HasProvider;

    public bool Shown
    {
        get => section switch
        {
            DashboardSection.Activity => shell.ShowActivity,
            DashboardSection.Popular => shell.ShowPopular,
            DashboardSection.Calendar => shell.ShowCalendar,
            DashboardSection.Recent => shell.ShowRecent,
            _ => false
        };
        set
        {
            switch (section)
            {
                case DashboardSection.Activity: shell.ShowActivity = value; break;
                case DashboardSection.Popular: shell.ShowPopular = value; break;
                case DashboardSection.Calendar: shell.ShowCalendar = value; break;
                case DashboardSection.Recent: shell.ShowRecent = value; break;
            }
        }
    }
}

public sealed partial class ShellViewModel
{
    public IReadOnlyList<DashboardRow> DashboardRows { get; private set; } = [];

    public bool ShowRecent
    {
        get => preferences.ShowRecent;
        set => Update(preferences with { ShowRecent = value });
    }

    public bool NoSections => !ShowActivity && !PopularVisible && !CalendarVisible && !ShowRecent;

    private void LoadDashboardOrder()
    {
        // Preserve saved positions and append any new sections missing from an older profile.
        DashboardRows = (preferences.DashboardOrder ?? []).Concat(Enum.GetValues<DashboardSection>())
            .Where(section => Enum.IsDefined(section))
            .Distinct().Select(section => new DashboardRow(this, section)).ToArray();
        Notify(nameof(DashboardRows));
    }

    public void MoveSection(DashboardSection section, int direction)
    {
        var order = DashboardRows.Select(row => row.Section).ToList();
        var from = order.IndexOf(section);
        var to = from + direction;
        if (from < 0 || direction == 0 || to < 0 || to >= order.Count)
        {
            return;
        }

        order.RemoveAt(from);
        order.Insert(to, section);
        Update(preferences with { DashboardOrder = order });
    }
}
