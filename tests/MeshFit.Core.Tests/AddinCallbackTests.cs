using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace MeshFit.Core.Tests
{
    /// <summary>
    /// SOLIDWORKS finds ribbon and right-click menu callbacks by name on the add-in object: OnMenu&lt;Cmd&gt; plus
    /// OnRibbonEnable&lt;Cmd&gt; (ribbon) or OnMenuEnable&lt;Cmd&gt; (context menu). A missing method makes a button
    /// silently dead, and nothing else notices. The add-in is net48 COM code, so this reads its source.
    /// (Replaces tools/check_callbacks.py, which needed Python and wasn't run by CI.)
    /// </summary>
    public class AddinCallbackTests
    {
        private static string AddinDir()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !Directory.Exists(Path.Combine(d.FullName, "src", "MeshFit.SolidWorks"))) d = d.Parent;
            Assert.True(d != null, "Repository root not found above " + AppContext.BaseDirectory);
            return Path.Combine(d.FullName, "src", "MeshFit.SolidWorks");
        }

        private static string Block(string src, string start)
        {
            int i = src.IndexOf(start, StringComparison.Ordinal);
            Assert.True(i >= 0, start + " not found");
            int end = src.IndexOf("};", i, StringComparison.Ordinal);
            return src.Substring(i, end - i);
        }

        [Fact]
        public void EveryRibbonAndMenuCommandHasItsCallbacks()
        {
            var dir = AddinDir();
            var src = string.Concat(Directory.GetFiles(dir, "SwAddin*.cs").Select(File.ReadAllText));
            var defined = Regex.Matches(src, @"public (?:void|int) (On\w+)\(").Cast<Match>().Select(m => m.Groups[1].Value).ToHashSet();

            var ribbon = Regex.Matches(Block(src, "RibbonCommands ="), @"\(Cmd\.(\w+),").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            var menu = Regex.Matches(Block(src, "MenuItems ="), @"Cmd\.(\w+)").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(ribbon);
            Assert.NotEmpty(menu);

            var missing = ribbon.SelectMany(c => new[] { "OnMenu" + c, "OnRibbonEnable" + c })
                .Concat(menu.SelectMany(c => new[] { "OnMenu" + c, "OnMenuEnable" + c }))
                .Where(n => !defined.Contains(n)).Distinct().OrderBy(n => n).ToList();
            Assert.True(missing.Count == 0, "Missing SOLIDWORKS callbacks (dead buttons): " + string.Join(", ", missing));
        }
    }
}
