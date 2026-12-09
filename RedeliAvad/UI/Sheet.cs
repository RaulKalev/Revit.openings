using System;
using System.Collections.Generic;

namespace RedeliAvad
{
    /// <summary>
    /// One in-window sheet (Sentinel pattern): a title, a message, an optional text field and one or two buttons.
    /// Sheets replace modal message boxes – the content behind is dimmed and focus stays in the sheet.
    /// </summary>
    public class SheetRequest
    {
        public string Title { get; set; }
        public string Message { get; set; }
        public bool IsError { get; set; }

        /// <summary>Primary button is destructive (red text, e.g. delete).</summary>
        public bool IsDestructive { get; set; }

        public string PrimaryText { get; set; } = "OK";

        /// <summary>Null = no secondary (cancel) button.</summary>
        public string SecondaryText { get; set; }

        /// <summary>Non-null = show a multi-line text field with this label.</summary>
        public string InputLabel { get; set; }
        public string InputText { get; set; } = "";

        /// <summary>Called with (primary chosen, input text).</summary>
        public Action<bool, string> Completed { get; set; }

        /// <summary>Optional number fields (label, value, unit). The values are read back into <see cref="SheetField.Value"/>
        /// before <see cref="Completed"/> runs; the sheet stays open while a value is not a valid number.</summary>
        public List<SheetField> Fields { get; set; }

        public bool HasSecondary => SecondaryText != null;
        public bool HasInput => InputLabel != null;
        public bool HasFields => Fields != null && Fields.Count > 0;
    }

    /// <summary>One number row in a sheet.</summary>
    public class SheetField
    {
        public string Label { get; set; }
        public string Unit { get; set; } = "mm";
        public double Value { get; set; }
        public double Min { get; set; }
        public double Max { get; set; } = 100000;
        public bool IsInteger { get; set; }
        public string ToolTip { get; set; }

        /// <summary>Non-null = a segmented choice instead of a number; <see cref="Value"/> is the chosen index.</summary>
        public string[] Options { get; set; }
        public bool IsChoice => Options != null && Options.Length > 0;

        /// <summary>Shown only while the choice field <see cref="ShowWhen"/> has <see cref="ShowWhenIndex"/> selected.</summary>
        public SheetField ShowWhen { get; set; }
        public int ShowWhenIndex { get; set; }

        /// <summary>False when the field was hidden at completion (its value was not edited).</summary>
        public bool WasShown { get; set; } = true;
    }

    /// <summary>Implemented by the window whose creation form can also edit placed openings (MainWindow).</summary>
    public interface IOpeningEditor
    {
        /// <summary>Shows the creation form prefilled from <paramref name="items"/>; <paramref name="apply"/> gets the result.</summary>
        void BeginEdit(System.Collections.Generic.List<OpeningManagerItem> items, Action<OpeningResizePayload> apply);
    }

    /// <summary>Implemented by the window that hosts sheets (MainWindow).</summary>
    public interface ISheetPresenter
    {
        void ShowSheet(SheetRequest request);
    }
}
