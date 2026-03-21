using Shared.Enums;
using System;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;

namespace XboxGamingBar.Data
{
    internal class LegionConflictProcessesProperty : WidgetProperty<string>
    {
        private readonly Page owner;
        private Action<string> callback;

        public LegionConflictProcessesProperty(Page inOwner) : base("", null, Function.LegionConflictProcesses)
        {
            owner = inOwner;
        }

        public void SetCallback(Action<string> inCallback)
        {
            callback = inCallback;
            callback?.Invoke(Value);
        }

        protected override async void NotifyPropertyChanged(string propertyName = "")
        {
            base.NotifyPropertyChanged(propertyName);

            if (owner != null && callback != null)
            {
                await owner.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    callback(Value);
                });
            }
        }
    }
}
