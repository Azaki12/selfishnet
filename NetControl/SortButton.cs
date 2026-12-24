using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;

namespace NetControl
{
    /// <summary>Column header that sorts a list; the active one shows the direction.</summary>
    public class SortButton : Button
    {
        protected override Type StyleKeyOverride => typeof(Button);

        public static readonly StyledProperty<string> LabelProperty =
            AvaloniaProperty.Register<SortButton, string>(nameof(Label));
        public string Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

        /// <summary>Which column this header stands for.</summary>
        public string Key { get; set; }

        /// <summary>True where the biggest value is the interesting one, such as speeds.</summary>
        public bool DescendingFirst { get; set; }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == LabelProperty) Content = Label;
        }

        /// <summary>Marks this header as the active one and clears the others in the same window.</summary>
        public void MarkOnly(bool descending)
        {
            if (TopLevel.GetTopLevel(this) is not { } window) return;
            foreach (ILogical item in window.GetLogicalDescendants())
            {
                if (item is not SortButton button) continue;
                bool active = button == this;
                button.Classes.Set("active", active);
                button.Content = !active ? button.Label : button.Label + (descending ? "  ▼" : "  ▲");
            }
        }
    }
}
