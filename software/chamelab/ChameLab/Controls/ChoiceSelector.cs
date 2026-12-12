using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using ChameLab.Plugins;

namespace ChameLab.Controls;

/// <summary>The same bounded choice values rendered as a dropdown, radio list, or pills.</summary>
public sealed class ChoiceSelector : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<PluginDialogOption>?> OptionsProperty =
        AvaloniaProperty.Register<ChoiceSelector, IReadOnlyList<PluginDialogOption>?>(nameof(Options));
    public static readonly StyledProperty<string?> SelectedValueProperty =
        AvaloniaProperty.Register<ChoiceSelector, string?>(nameof(SelectedValue), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<string> PresentationProperty =
        AvaloniaProperty.Register<ChoiceSelector, string>(nameof(Presentation), "dropdown");
    private readonly List<(RadioButton Button, string Value)> _buttons = [];
    private ComboBox? _dropdown;
    private bool _syncing;

    public IReadOnlyList<PluginDialogOption>? Options { get => GetValue(OptionsProperty); set => SetValue(OptionsProperty, value); }
    public string? SelectedValue { get => GetValue(SelectedValueProperty); set => SetValue(SelectedValueProperty, value); }
    public string Presentation { get => GetValue(PresentationProperty); set => SetValue(PresentationProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OptionsProperty || change.Property == PresentationProperty) Rebuild();
        else if (change.Property == SelectedValueProperty) Sync();
    }

    private void Rebuild()
    {
        _buttons.Clear();
        _dropdown = null;
        if (Presentation == "dropdown")
        {
            var dropdown = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = Options,
                ItemTemplate = new FuncDataTemplate<PluginDialogOption>((option, _) => Label(option)),
            };
            dropdown.SelectionChanged += (_, _) =>
            {
                if (!_syncing) SetCurrentValue(SelectedValueProperty, (dropdown.SelectedItem as PluginDialogOption)?.Value);
            };
            _dropdown = dropdown;
            Content = dropdown;
        }
        else
        {
            var pills = Presentation == "pills";
            Panel panel = pills ? new FitGrid { Columns = Math.Max(1, Options?.Count ?? 0) } : new StackPanel { Spacing = 8 };
            var group = Guid.NewGuid().ToString();
            foreach (var option in Options ?? [])
            {
                var button = new RadioButton { GroupName = group, Content = Label(option, pills) };
                if (pills)
                {
                    button.Classes.Add("segment");
                    button.HorizontalContentAlignment = HorizontalAlignment.Left;
                }
                button.PropertyChanged += (_, e) =>
                {
                    if (!_syncing && e.Property == ToggleButton.IsCheckedProperty && button.IsChecked == true)
                        SetCurrentValue(SelectedValueProperty, option.Value);
                };
                _buttons.Add((button, option.Value));
                panel.Children.Add(button);
            }
            if (pills)
            {
                var border = new Border { Child = panel };
                border.Classes.Add("segmented");
                border.Classes.Add("compact");
                Content = border;
            }
            else Content = panel;
        }
        Sync();
    }

    private static Control Label(PluginDialogOption? option, bool pills = false)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = option?.Label,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontWeight = pills ? Avalonia.Media.FontWeight.SemiBold : Avalonia.Media.FontWeight.Normal,
        });
        if (!string.IsNullOrEmpty(option?.Description))
        {
            var description = new TextBlock { Text = option.Description, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            description.Classes.Add("caption");
            panel.Children.Add(description);
        }
        return panel;
    }

    private void Sync()
    {
        _syncing = true;
        if (_dropdown is not null) _dropdown.SelectedItem = Options?.FirstOrDefault(o => o.Value == SelectedValue);
        foreach (var (button, value) in _buttons) button.IsChecked = value == SelectedValue;
        _syncing = false;
    }
}
