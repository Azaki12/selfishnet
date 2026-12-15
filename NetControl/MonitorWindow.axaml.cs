using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using System.Collections.ObjectModel;

namespace NetControl
{
    /// <summary>
    /// Compact, always-on-top, frameless monitor window showing each device's live
    /// download/upload rate. Bound to the same device collection as the main window,
    /// so it updates in real time and keeps running while the main window is in the tray.
    /// </summary>
    public partial class MonitorWindow : Window
    {
        public MonitorWindow()
        {
            InitializeComponent();
        }

        public MonitorWindow(ObservableCollection<PC> devices) : this()
        {
            var list = this.FindControl<ListBox>("MonitorList");
            if (list != null) list.ItemsSource = devices;
        }

        private void OnHeaderPressed(object sender, PointerPressedEventArgs e)
        {
            // Allow the frameless window to be dragged by its header.
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
            }
        }

        private void OnResizePressed(object sender, PointerPressedEventArgs e)
        {
            // Frameless windows have no native resize border, so drive it from the grip.
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginResizeDrag(WindowEdge.SouthEast, e);
            }
        }

        public void OnMonitorClose(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
