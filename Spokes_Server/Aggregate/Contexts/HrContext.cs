namespace Spokes_Server.Aggregate.Contexts;

using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Modules;

/// <summary>
/// Base directory & calendar bounded context (Members/Employees, Groups/Teams, Calendar Events).
/// Business-specific HR/workforce repositories (Timesheets, PayRuns, WeeklyPlans, HourBank,
/// Extended HR and workforce records live in optional add-on modules.
/// </summary>
public class HrContext : ISpokesDataContext
{
    public virtual EmployeeRepository Employees { get; }
    public virtual TeamRepository Teams { get; }
    public virtual CalendarEventRepository CalendarEvents { get; }

    protected HrContext()
    {
        Employees = null!;
        Teams = null!;
        CalendarEvents = null!;
    }

    [ActivatorUtilitiesConstructor]
    public HrContext(
        EmployeeRepository employees,
        TeamRepository teams,
        CalendarEventRepository calendarEvents)
    {
        Employees = employees;
        Teams = teams;
        CalendarEvents = calendarEvents;
    }

    public virtual void Initialize()
    {
        Parallel.Invoke(
            () => Employees?.LoadFromDisk(),
            () => Teams?.LoadFromDisk(),
            () => CalendarEvents?.LoadFromDisk()
        );
    }
}
