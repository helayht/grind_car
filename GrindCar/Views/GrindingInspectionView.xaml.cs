using System;
using System.Windows;
using System.Windows.Controls;
using GrindCar.ViewModels;

namespace GrindCar.Views;

public partial class GrindingInspectionView : UserControl
{
    public GrindingInspectionView(MainWindowMeasurementViewModel measurement)
    {
        InitializeComponent();
        DataContext = measurement;
    }

    private async void StartInspection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ((MainWindowMeasurementViewModel)DataContext).InspectAfterGrindingAsync();
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "磨后复测评价", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
