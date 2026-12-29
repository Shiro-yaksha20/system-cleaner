using System;
using System.Windows;
using SystemCleaner.App.ViewModels;
using SystemCleaner.App.Services;

namespace SystemCleaner.App;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        try
        {
            await viewModel.InitializeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Log(ex, nameof(MainWindow));
            MessageBox.Show(this,
                "System Cleaner failed to initialize. Please check the logs for more details.",
                "Initialization Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }
}
