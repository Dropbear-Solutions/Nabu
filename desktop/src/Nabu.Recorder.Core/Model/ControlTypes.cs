namespace Nabu.Recorder.Core.Model;

/// <summary>DSK-02: UI Automation control type ids (UIA_ButtonControlTypeId and so on) and the names steps carry.</summary>
public static class ControlTypes
{
    public const int Button = 50000;
    public const int CheckBox = 50002;
    public const int ComboBox = 50003;
    public const int Edit = 50004;
    public const int Hyperlink = 50005;
    public const int ListItem = 50007;
    public const int List = 50008;
    public const int MenuItem = 50011;
    public const int RadioButton = 50013;
    public const int TabItem = 50019;
    public const int Text = 50020;
    public const int TreeItem = 50024;
    public const int Document = 50030;
    public const int SplitButton = 50031;
    public const int Window = 50032;
    public const int Pane = 50033;

    private static readonly string[] Names =
    [
        "Button", "Calendar", "CheckBox", "ComboBox", "Edit", "Hyperlink", "Image", "ListItem", "List", "Menu", "MenuBar",
        "MenuItem", "ProgressBar", "RadioButton", "ScrollBar", "Slider", "Spinner", "StatusBar", "Tab", "TabItem", "Text",
        "ToolBar", "ToolTip", "Tree", "TreeItem", "Custom", "Group", "Thumb", "DataGrid", "DataItem", "Document",
        "SplitButton", "Window", "Pane", "Header", "HeaderItem", "Table", "TitleBar", "Separator", "SemanticZoom", "AppBar",
    ];

    /// <summary>The name of a control type id; null for an id UI Automation does not define.</summary>
    public static string? Name(int id) => id - Button is var index && index >= 0 && index < Names.Length ? Names[index] : null;

    /// <summary>Controls a person types into, whose value is read when they lose focus (never a password).</summary>
    public static bool TakesText(string? controlType) => controlType is "Edit" or "Document" or "ComboBox";

    /// <summary>Controls a click turns on or off: their new state becomes a check step.</summary>
    public static bool Toggles(string? controlType) => controlType is "CheckBox" or "RadioButton";
}
