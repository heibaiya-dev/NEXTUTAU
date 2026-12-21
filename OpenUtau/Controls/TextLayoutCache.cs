using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;

namespace OpenUtau.App.Controls {
    static class TextLayoutCache {
        private static FontFamily? cachedUiFontFamily;
        // 值类型键避免每次绘制分配 Tuple。保留最近使用的歌词、音素和标尺排版。
        private const int Capacity = 4096;
        private readonly record struct Key(string Text, IBrush Brush, double Size, bool Bold, bool UiFont, FontFamily Family);
        private static readonly Dictionary<Key, LinkedListNode<(Key Key, TextLayout Layout)>> cache = new();
        private static readonly LinkedList<(Key Key, TextLayout Layout)> recent = new();

        public static void Clear() {
            foreach (var entry in recent) entry.Layout.Dispose();
            recent.Clear();
            cache.Clear();
            cachedUiFontFamily = null;
        }

        public static TextLayout Get(string text, IBrush brush, double fontSize, bool bold = false, bool useUiFont = true) {
            var fontFamily = GetUiFontFamily(useUiFont);
            var key = new Key(text, brush, fontSize, bold, useUiFont, fontFamily);
            if (cache.TryGetValue(key, out var node)) {
                if (node != recent.First) {
                    recent.Remove(node);
                    recent.AddFirst(node);
                }
                return node.Value.Layout;
            }
            var fontWeight = bold ? FontWeight.Bold : FontWeight.Normal;
            var textLayout = new TextLayout(text, new Typeface(fontFamily, weight: fontWeight),
                fontSize, brush, TextAlignment.Left, TextWrapping.NoWrap);
            if (recent.Count == Capacity) {
                node = recent.Last!;
                recent.RemoveLast();
                cache.Remove(node.Value.Key);
                node.Value.Layout.Dispose();
                node.Value = (key, textLayout);
                recent.AddFirst(node);
            } else {
                node = recent.AddFirst((key, textLayout));
            }
            cache.Add(key, node);
            return textLayout;
        }

        private static FontFamily GetUiFontFamily(bool useUiFont) {
            if (!useUiFont) {
                return FontFamily.Default;
            }
            if (cachedUiFontFamily == null) {
                cachedUiFontFamily =
                    Application.Current?.Resources.TryGetResource(
                        "ui.fontfamily", ThemeVariant.Default, out var resource) == true
                    && resource is FontFamily fontFamily
                        ? fontFamily
                        : FontFamily.Default;
            }
            return cachedUiFontFamily;
        }
    }
}
