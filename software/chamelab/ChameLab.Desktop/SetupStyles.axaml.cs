using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace ChameLab.Desktop;

internal partial class SetupStyles : Styles
{
    public SetupStyles() => AvaloniaXamlLoader.Load(this);
}
