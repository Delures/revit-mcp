using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RevitMCP.Cli.Dialogs
{
    /// <summary>
    /// Pure helper for normalizing dialog button labels, matching buttons by name/index,
    /// and classifying potentially destructive actions that require explicit user confirmation.
    /// </summary>
    public static class DialogButtonClassifier
    {
        private static readonly string[] DangerousButtonKeywords =
        {
            "delete", "удалить", "удаление",
            "overwrite", "перезаписать", "заменить", "replace",
            "save", "сохранить",
            "upgrade", "обновить версию",
            "discard", "отбросить", "не сохранять", "don't save",
            "purge", "очистить",
            "relinquish", "освободить",
            "synchronize", "синхронизировать",
            "detach", "отсоединить",
            "remove", "erase", "destroy"
        };

        private static readonly string[] ConfirmButtonLabels =
        {
            "yes", "да", "continue", "продолжить", "ok", "ок"
        };

        private static readonly string[] DangerousContextKeywords =
        {
            "delete", "удалить", "удален",
            "save changes", "сохранить изменения",
            "overwrite", "перезаписать", "заменить",
            "upgrade", "обновление модели", "обновить модель",
            "cannot be undone", "нельзя отменить", "необратим",
            "permanently", "безвозвратно",
            "discard changes", "отменить изменения"
        };

        /// <summary>
        /// Strips Win32 mnemonic ampersands (&amp;OK -> OK, Save &amp;&amp; Close -> Save &amp; Close)
        /// and collapses whitespace.
        /// </summary>
        public static string NormalizeButtonText(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(raw.Length);
            bool prevSpace = false;

            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch == '&')
                {
                    if (i + 1 < raw.Length && raw[i + 1] == '&')
                    {
                        sb.Append('&');
                        i++;
                        prevSpace = false;
                    }
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }

                sb.Append(ch);
                prevSpace = false;
            }

            return sb.ToString().Trim();
        }

        public static bool IsButtonDangerous(string? buttonText, string? dialogTitle, IEnumerable<string>? dialogMessages)
        {
            string normalized = NormalizeButtonText(buttonText);
            if (string.IsNullOrEmpty(normalized))
            {
                return false;
            }

            foreach (string keyword in DangerousButtonKeywords)
            {
                if (normalized.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            // Generic confirmation buttons ("Yes"/"Да"/"OK") become dangerous when the dialog asks
            // about a destructive operation (saving changes, deleting elements, upgrading model, etc.).
            bool isGenericConfirm = ConfirmButtonLabels.Any(label =>
                string.Equals(normalized, label, StringComparison.OrdinalIgnoreCase));

            if (!isGenericConfirm)
            {
                return false;
            }

            string combinedContext = (dialogTitle ?? string.Empty) + "\n" +
                (dialogMessages != null ? string.Join("\n", dialogMessages) : string.Empty);

            foreach (string ctxKeyword in DangerousContextKeywords)
            {
                if (combinedContext.IndexOf(ctxKeyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        public static RevitDialogButtonInfo? FindMatchingButton(
            IReadOnlyList<RevitDialogButtonInfo> buttons,
            string? buttonText,
            int? buttonIndex,
            out string? error)
        {
            error = null;

            if (buttons == null || buttons.Count == 0)
            {
                error = "The dialog has no clickable buttons detected.";
                return null;
            }

            if (buttonIndex.HasValue)
            {
                if (buttonIndex.Value < 0 || buttonIndex.Value >= buttons.Count)
                {
                    error = $"buttonIndex {buttonIndex.Value} is out of range (0..{buttons.Count - 1}).";
                    return null;
                }

                return buttons[buttonIndex.Value];
            }

            if (string.IsNullOrWhiteSpace(buttonText))
            {
                error = "Specify either 'button' (button text) or 'buttonIndex' (0-based index from inspect).";
                return null;
            }

            string target = NormalizeButtonText(buttonText);

            // 1. Exact case-insensitive match
            var exact = buttons.FirstOrDefault(b =>
                string.Equals(NormalizeButtonText(b.Text), target, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }

            // 2. Unique substring match
            var partial = buttons
                .Where(b => NormalizeButtonText(b.Text).IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            if (partial.Count == 1)
            {
                return partial[0];
            }

            if (partial.Count > 1)
            {
                string choices = string.Join(", ", partial.Select(b => $"[{b.Index}] '{b.Text}'"));
                error = $"Button text '{buttonText}' is ambiguous; matches: {choices}. Specify exact text or buttonIndex.";
                return null;
            }

            string available = string.Join(", ", buttons.Select(b => $"[{b.Index}] '{b.Text}'"));
            error = $"Button '{buttonText}' was not found. Available buttons: {available}.";
            return null;
        }
    }
}
