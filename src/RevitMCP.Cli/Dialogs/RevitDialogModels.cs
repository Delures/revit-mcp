using System.Collections.Generic;

namespace RevitMCP.Cli.Dialogs
{
    public sealed class RevitDialogButtonInfo
    {
        public int Index { get; set; }
        public string Text { get; set; } = string.Empty;
        public int ControlId { get; set; }
        public long WindowHandle { get; set; }
        public bool IsDangerous { get; set; }
    }

    public sealed class RevitDialogInfo
    {
        public long WindowHandle { get; set; }
        public int ProcessId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public bool IsModal { get; set; }
        public List<string> Messages { get; set; } = new();
        public List<RevitDialogButtonInfo> Buttons { get; set; } = new();
    }

    public sealed class DialogActionResult
    {
        public bool Success { get; set; }
        public string Action { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public bool RequiresConfirmation { get; set; }
        public RevitDialogInfo? Dialog { get; set; }
        public RevitDialogButtonInfo? ClickedButton { get; set; }
    }

    public interface IRevitDialogInspector
    {
        IReadOnlyList<RevitDialogInfo> ListDialogs(int processId, long mainWindowHandle = 0);
        DialogActionResult ClickButton(int processId, long dialogHandle, RevitDialogButtonInfo button);
        DialogActionResult CloseDialog(int processId, long dialogHandle);
    }
}
