using System;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mirror.Extensions;
using Mirror.Framework.Models;
using Mirror.WindowModels;

namespace Mirror.Windows;

public partial class MainWindow : WindowBase<MainWindowModel>
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = WindowModel;
        if (OperatingSystem.IsMacOS())
            KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.E, KeyModifiers.Meta), Command = new CommunityToolkit.Mvvm.Input.RelayCommand(WindowModel.RequestEditProfile) });
        
        Navigation.App.Initialize(MainNavigationView);
        Navigation.App.OnNavigate += WindowModel.OnNavigationItemSelected;

        WindowModel.Initialize();
    }

    public void OnEditProfile(object? sender, RoutedEventArgs e)
    {  
        WindowModel.RequestEditProfile();
    }
    
    public void OnEditLinkedProfile(object? sender, RoutedEventArgs e)
    {  
        WindowModel.RequestEditLinkedProfile();
    }
}
