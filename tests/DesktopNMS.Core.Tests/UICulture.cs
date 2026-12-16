using System.Globalization;
using System.Runtime.CompilerServices;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// Shows Core's text in another interface language for one test, and puts
/// the thread's language back after. The regional format is left alone, as
/// the apps leave it.
/// </summary>
internal sealed class UICulture : IDisposable
{
    private readonly CultureInfo _previous = CultureInfo.CurrentUICulture;

    public UICulture(string name)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
    }

    public void Dispose() => CultureInfo.CurrentUICulture = _previous;

    /// <summary>
    /// Core's text follows the interface language (#169), and most tests
    /// check its English. So every test starts in British English, whatever
    /// language the machine running them is set to.
    /// </summary>
    [ModuleInitializer]
    internal static void StartInEnglish()
    {
        var english = CultureInfo.GetCultureInfo("en-GB");
        CultureInfo.DefaultThreadCurrentUICulture = english;
        CultureInfo.CurrentUICulture = english;
    }
}
