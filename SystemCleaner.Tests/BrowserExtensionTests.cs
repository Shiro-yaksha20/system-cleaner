using SystemCleaner.Core.Uninstall;

namespace SystemCleaner.Tests;

public sealed class BrowserExtensionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("SystemCleanerTests_").FullName;

    [Fact]
    public void Extensions_AreListedByNameInEveryBrowserAndProfile()
    {
        Write("Google/Chrome/User Data/Default/Extensions/aaaa/1.0_0/manifest.json", "{ \"name\": \"Plain\" }");
        Write("BraveSoftware/Brave-Browser/User Data/Profile 1/Extensions/bbbb/2.0_0/manifest.json", "{ \"name\": \"__MSG_appName__\", \"default_locale\": \"en\" }");
        Write("BraveSoftware/Brave-Browser/User Data/Profile 1/Extensions/bbbb/2.0_0/_locales/en/messages.json", "{ \"appname\": { \"message\": \"Translated\" }, }");
        Write("Mozilla/Firefox/Profiles/x1.work/extensions/blocker@example.org.xpi", "");
        Write("Mozilla/Firefox/Profiles/x1.work/extensions.json", "{ \"addons\": [ { \"id\": \"blocker@example.org\", \"defaultLocale\": { \"name\": \"Blocker\" } } ] }");

        var issues = new List<string>();
        var found = BrowserExtensionScanner.Scan(_root, _root, issues);

        Assert.Equal(["Chrome Plain", "Brave Translated", "Firefox Blocker"], found.Select(item => $"{item.Browser} {item.Name}"));
        Assert.Empty(issues);
    }

    [Fact]
    public void Extensions_WithADamagedManifestDoNotHideTheOthers()
    {
        Write("Google/Chrome/User Data/Default/Extensions/aaaa/1.0_0/manifest.json", "{ broken");
        Write("Google/Chrome/User Data/Default/Extensions/bbbb/1.0_0/manifest.json", "{ \"name\": \"__MSG_x__\" }");
        Write("Microsoft/Edge/User Data/Default/Extensions/cccc/1.0_0/manifest.json", "{ \"name\": \"Fine\" }");
        Write("Mozilla/Firefox/Profiles/x1.default/extensions/id@example.org.xpi", "");

        var issues = new List<string>();
        var found = BrowserExtensionScanner.Scan(_root, _root, issues);

        Assert.Equal(["Fine", "aaaa", "bbbb", "id@example.org"], found.Select(item => item.Name).Order(StringComparer.Ordinal));
        Assert.Equal(3, issues.Count);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relativePath, string text)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
