using System.Xml.Linq;

namespace PreySense.Tests;

[TestClass]
public class TuningNavigationTests
{
    private static string Root()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PreySense.slnx"))) root = root.Parent;
        return root?.FullName ?? throw new InvalidOperationException("Solution not found.");
    }

    [TestMethod]
    public void TuningNavigationIsAlwaysVisibleAndSettingsStayInSettings()
    {
        var settings = XDocument.Load(Path.Combine(Root(), "PreySense.Frontend", "Views", "SettingsWindow.xaml"));
        var tuning = XDocument.Load(Path.Combine(Root(), "PreySense.Frontend", "Views", "ModeSettingsWindow.xaml"));
        var main = XDocument.Load(Path.Combine(Root(), "PreySense.Frontend", "MainWindow.xaml"));
        Assert.IsFalse(settings.Descendants().Any(e => ((string?)e.Attribute("Title"))?.Contains("Enable_Tuning", StringComparison.Ordinal) == true));
        Assert.IsFalse(tuning.Descendants().Any(e => ((string?)e.Attribute("Title"))?.Contains("Enable_Tuning", StringComparison.Ordinal) == true));
        Assert.IsFalse(tuning.Descendants().Any(e => (string?)e.Attribute("Title") == "{loc:Translate Tuning_Settings}"));
        Assert.IsTrue(tuning.Descendants().Any(e => e.Name.LocalName == "Expander" && (string?)e.Attribute("Header") == "{loc:Translate Tuning_Settings}"));
        // Fork: no Games tab. Overlay spans the first two columns of the second row.
        Assert.IsFalse(main.Descendants().Any(e => e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.AutomationId" && a.Value == "BtnNavGames")));
        var metricsButton = main.Descendants().Single(e => e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.AutomationId" && a.Value == "BtnNavMetrics"));
        Assert.IsNull(metricsButton.Attribute("Visibility"));
        // DESIGN.md: Dashboard navigation is a 3 × 2 grid (not a single-row UniformGrid).
        Assert.AreEqual("Grid", metricsButton.Parent!.Name.LocalName);
        Assert.AreEqual("2", (string?)metricsButton.Attribute("Grid.Row"));
        Assert.AreEqual("0", (string?)metricsButton.Attribute("Grid.Column"));

        var modeButton = main.Descendants().Single(e => e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.AutomationId" && a.Value == "BtnNavMode"));
        Assert.IsNull(modeButton.Attribute("Visibility"));
        Assert.AreEqual("0", (string?)modeButton.Attribute("Grid.Row"));
        Assert.AreEqual("0", (string?)modeButton.Attribute("Grid.Column"));
        Assert.AreEqual(metricsButton.Parent, modeButton.Parent);
        var quit = settings.Descendants().Single(e => e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.AutomationId" && a.Value == "BtnSettingsQuit"));
        Assert.IsNull(quit.Attribute("Visibility"));
        Assert.IsFalse(main.Descendants().Any(e => e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.AutomationId" && a.Value is "BtnNavQuit" or "BtnOverflow")));
    }
}
