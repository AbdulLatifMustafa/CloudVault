namespace CloudVault.Desktop.Controls;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

/// <summary>
/// Centralized monochrome SF-Symbols-inspired vector icon control bound to Themes/AppIcons.xaml.
/// Automatically inherits theme-aware Foreground with consistent optical stroke weight.
/// </summary>
public partial class LucideIcon : UserControl
{
    public static readonly DependencyProperty IconKeyProperty = DependencyProperty.Register(
        nameof(IconKey), typeof(string), typeof(LucideIcon),
        new PropertyMetadata("IconFile", OnIconChanged));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(LucideIcon),
        new PropertyMetadata(1.65, OnStrokeChanged));

    public string IconKey
    {
        get => (string)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public LucideIcon()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateGeometry();
    }

    private static void OnIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((LucideIcon)d).UpdateGeometry();

    private static void OnStrokeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((LucideIcon)d).IconPath.StrokeThickness = (double)e.NewValue;

    private void UpdateGeometry()
    {
        if (string.IsNullOrWhiteSpace(IconKey)) return;
        if (Application.Current?.TryFindResource(IconKey) is Geometry g)
        {
            IconPath.Data = g;
        }
    }
}
