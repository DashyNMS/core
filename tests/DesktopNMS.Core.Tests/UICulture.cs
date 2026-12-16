using System.Globalization;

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
}
