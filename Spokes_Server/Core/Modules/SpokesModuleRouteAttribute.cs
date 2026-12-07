using System;

namespace Spokes_Server.Core.Modules;

/// <summary>
/// Declarative attribute marking a Razor page or component as owned by a specific Spokes module.
/// When the owning module is not installed or not currently active, Routes.razor blocks access.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class SpokesModuleRouteAttribute : Attribute
{
    public string ModuleId { get; }

    public SpokesModuleRouteAttribute(string moduleId)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
            throw new ArgumentException("ModuleId cannot be null or whitespace.", nameof(moduleId));
        ModuleId = moduleId;
    }
}
