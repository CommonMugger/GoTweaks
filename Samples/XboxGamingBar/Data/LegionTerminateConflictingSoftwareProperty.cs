using Shared.Enums;

namespace XboxGamingBar.Data
{
    internal class LegionTerminateConflictingSoftwareProperty : WidgetProperty<bool>
    {
        public LegionTerminateConflictingSoftwareProperty() : base(false, null, Function.LegionTerminateConflictingSoftware)
        {
        }
    }
}
