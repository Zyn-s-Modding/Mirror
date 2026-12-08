using System;
using System.Collections.Generic;
using System.Xml;

using Avalonia.Media;
using Avalonia.Platform;

using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using AvaloniaEdit.Search;

namespace Mirror.Controls.Json;

/* The json view: a read-only editor coloured the way the rest of Mirror is, with every object and
 * array foldable and the editor's own find bar on Ctrl/Cmd+F, which is what FModel gives a package */
public static class JsonEditor
{
    private static IHighlightingDefinition? highlighting;

    private static IHighlightingDefinition Highlighting
    {
        get
        {
            if (highlighting is not null) return highlighting;

            using var stream = AssetLoader.Open(new Uri("avares://Mirror/Assets/Highlighting/Json.xshd"));
            using var reader = XmlReader.Create(stream);

            return highlighting = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        }
    }

    public sealed class Session
    {
        internal FoldingManager? Folding;
    }

    public static Session Install(TextEditor editor)
    {
        editor.IsReadOnly = true;
        editor.ShowLineNumbers = true;
        editor.WordWrap = false;
        editor.SyntaxHighlighting = Highlighting;
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.HighlightCurrentLine = true;
        editor.Options.AllowScrollBelowDocument = false;
        editor.TextArea.TextView.CurrentLineBackground = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
        editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent);
        editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x2C, 0x5E, 0xD4));
        editor.TextArea.SelectionForeground = null;
        editor.LineNumbersForeground = new SolidColorBrush(Color.FromRgb(0x46, 0x4C, 0x56));

        SearchPanel.Install(editor);

        return new Session();
    }

    public static void Show(TextEditor editor, Session session, string text)
    {
        /* A folding manager is tied to the document it was put on, so it goes with the old one */
        if (session.Folding is { } previous) FoldingManager.Uninstall(previous);

        editor.Document = new TextDocument(text);

        session.Folding = FoldingManager.Install(editor.TextArea);
        session.Folding.UpdateFoldings(Folds(editor.Document), -1);

        editor.ScrollToHome();
    }

    /* Every { } and [ ] that spans more than one line, skipping what is inside strings */
    private static IEnumerable<NewFolding> Folds(TextDocument document)
    {
        var folds = new List<NewFolding>();
        var open = new Stack<(int Offset, char Kind)>();
        var text = document.Text;
        var inString = false;

        for (var at = 0; at < text.Length; at++)
        {
            var current = text[at];

            if (inString)
            {
                if (current == '\\') at++;
                else if (current == '"') inString = false;

                continue;
            }

            switch (current)
            {
                case '"':
                    inString = true;
                    break;

                case '{':
                case '[':
                    open.Push((at, current));
                    break;

                case '}':
                case ']':
                    if (open.Count == 0) break;

                    var (start, kind) = open.Pop();

                    if (document.GetLineByOffset(start).LineNumber != document.GetLineByOffset(at).LineNumber)
                    {
                        folds.Add(new NewFolding(start, at + 1) { Name = kind == '{' ? "{…}" : "[…]" });
                    }

                    break;
            }
        }

        folds.Sort((a, b) => a.StartOffset.CompareTo(b.StartOffset));

        return folds;
    }
}
