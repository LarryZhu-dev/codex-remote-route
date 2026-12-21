using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Markup;
using System.Xml;
using System.Xml.Linq;
using System.Windows.Controls;
using System.Windows.Media;

namespace RemoteRoute
{
    internal static class XamlCheck
    {
#if XAML_CHECK
        [STAThread]
        public static int Main(string[] args)
        {
            try { Run(args[0]); Console.WriteLine("PASS"); return 0; }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
#endif

        private static void CheckText(Window ui, string name, int length, int lines)
        {
            var block = (TextBlock)ui.FindName(name);
            block.Text = new string('联', length);
            var panel = (Viewbox)ui.Content;
            panel.Measure(new Size(528, 574));
            panel.Arrange(new Rect(0,0,528,574));
            panel.UpdateLayout();
            if (block.ActualWidth < 1 || block.ActualHeight < 1)
                throw new Exception("empty " + name);
            var check = new TextBlock {
                Text = block.Text, FontFamily = block.FontFamily, FontSize = block.FontSize,
                FontWeight = block.FontWeight, TextWrapping = block.TextWrapping,
                LineStackingStrategy = block.LineStackingStrategy, LineHeight = block.LineHeight
            };
            TextOptions.SetTextFormattingMode(check,TextFormattingMode.Display);
            check.Measure(new Size(block.ActualWidth, Double.PositiveInfinity));
            if (check.DesiredSize.Height > block.ActualHeight+2 || check.DesiredSize.Width > block.ActualWidth+2 ||
                (!Double.IsNaN(block.LineHeight) && check.DesiredSize.Height > lines*block.LineHeight+2))
                throw new Exception("clipped " + name + " " + check.DesiredSize + " / " + block.RenderSize);
        }

        public static void Run(string path)
        {
            string text = File.ReadAllText(path);
            XDocument document = XDocument.Parse(text, LoadOptions.SetLineInfo);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XElement window = document.Root;
            if (window == null || window.Name != p + "Window") throw new InvalidOperationException("root");
            if ((string)window.Attribute("Title") != "Codex 手机连接助手") throw new InvalidOperationException("title");
            if ((string)window.Attribute("Width") != "550" || (string)window.Attribute("Height") != "620") throw new InvalidOperationException("size");
            string[] names = { "Brand","Heading","Body","Hint","Caption","Primary","More","Arrow","LinkGlyph","AcceptGlyph",
                "Dot0","Dot1","Dot2","Num0","Num1","Num2","Stage0","Stage1","Stage2" };
            foreach (string name in names)
                if (!document.Descendants().Any(e => (string)e.Attribute(x + "Name") == name))
                    throw new InvalidOperationException("missing " + name);
            XElement menu = document.Descendants(p + "ContextMenu").Single();
            string[] tags = menu.Descendants(p + "MenuItem").Select(xe => (string)xe.Attribute("Tag")).Where(v => v != null).ToArray();
            string[] required = { "refresh","test","info","switch","pair","verify","pause","undo","remove" };
            if (!required.All(tags.Contains)) throw new InvalidOperationException("menu");
            if (!document.Descendants(p + "Viewbox").Any()) throw new InvalidOperationException("viewbox");
            if (!document.Descendants(p + "Canvas").Any()) throw new InvalidOperationException("vector");
            using (XmlReader reader = XmlReader.Create(new StringReader(text)))
            {
                object loaded = XamlReader.Load(reader);
                Window ui = loaded as Window;
                if (ui == null) throw new InvalidOperationException("load");
                foreach (string name in names)
                    if (ui.FindName(name) == null) throw new InvalidOperationException("not found " + name);
                if (ui.Width < 500 || ui.Height < 560) throw new InvalidOperationException("dimensions");
                CheckText(ui, "Heading", 14, 1);
                CheckText(ui, "Body", 70, 3);
                CheckText(ui, "Hint", 40, 2);
                CheckText(ui, "Caption", 10, 1);
                var panel = (Viewbox)ui.Content;
                foreach(Size s in new[] { new Size(528,574), new Size(410,476), new Size(310,330) }) {
                    panel.Measure(s); panel.Arrange(new Rect(new Point(0,0),s));
                    panel.UpdateLayout();
                    foreach (var name in names.Except(new[]{"AcceptGlyph"})) {
                        var el = (FrameworkElement)ui.FindName(name);
                        var pos = el.TransformToAncestor(panel).TransformBounds(new Rect(new Point(0,0),el.RenderSize));
                        if (pos.Right>s.Width+2 || pos.Bottom>s.Height+2 || pos.Left< -2 || pos.Top< -2)
                            throw new Exception("overflow " + name + " " + pos + " / " + s);
                    }
                }
                ui.Close();
            }
        }
    }
}
