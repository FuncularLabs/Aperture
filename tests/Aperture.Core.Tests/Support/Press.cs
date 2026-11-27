using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// A button pressed as UI Automation presses it (review round 44, R N-2): it must be shown, and its own OnClick runs, so a
/// disabled button refuses (ElementNotEnabledException) and an IsCancel button closes its dialog. Raising Click directly ran
/// the handler whatever the button's state, and skipped OnClick.
/// </summary>
public static class Press
{
    public static void Button(Button button)
    {
        Assert.True(button.IsVisible, $"{button.Name} isn't shown");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    }
}
