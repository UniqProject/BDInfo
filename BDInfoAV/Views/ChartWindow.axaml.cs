//============================================================================
// BDInfo - Blu-ray Video and Audio Analysis Tool
// Copyright © 2010 Cinema Squid
//
// This library is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This library is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this library; if not, write to the Free Software
// Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
//=============================================================================

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using BDInfo.ViewModels;

namespace BDInfo.Views;

public partial class ChartWindow : Window
{
    public ChartWindow()
    {
        InitializeComponent();
        ConfigureContextMenuHandlers();

        this.Position = BDInfoSettings.WindowLocation;
    }

    public ChartWindow(Avalonia.PixelPoint location)
    {
        InitializeComponent();
        ConfigureContextMenuHandlers();

        this.Position = new PixelPoint(location.X, location.Y);
    }

    private void ConfigureContextMenuHandlers()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            if (DataContext is ChartWindowViewModel vm)
            {
                vm.RefreshTheme();
            }
        };

        // Prevent OxyPlot's PlotBase from capturing the pointer on right-click
        // (which otherwise blocks ContextMenu light-dismiss/input and mutates ContextMenu.IsVisible).
        PlotViewControl.AddHandler(PointerPressedEvent, OnPlotPointerPressedTunnel, RoutingStrategies.Tunnel);
        PlotBorder.AddHandler(PointerReleasedEvent, OnPlotBorderPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnPlotPointerPressedTunnel(object sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(PlotViewControl).Properties.IsRightButtonPressed)
            return;

        if (ChartContextMenu.IsOpen)
        {
            ChartContextMenu.Close();
        }

        e.Handled = true;
    }

    private void OnPlotBorderPointerReleased(object sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right)
            return;

        e.Pointer.Capture(null);
        ChartContextMenu.IsVisible = true;
        if (!ChartContextMenu.IsOpen)
        {
            ChartContextMenu.Open(PlotBorder);
        }

        e.Handled = true;
    }

    private void OnPlotPointerMoved(object sender, PointerEventArgs e)
    {
        if (DataContext is not ChartWindowViewModel vm) return;
        var pos = e.GetPosition(PlotViewControl);
        vm.UpdateHoverPosition(pos.X, pos.Y);
    }

    private void OnPlotPointerExited(object sender, PointerEventArgs e)
    {
        if (DataContext is ChartWindowViewModel vm)
            vm.ClearHoverPosition();
    }
}