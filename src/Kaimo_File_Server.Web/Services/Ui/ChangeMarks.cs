namespace Kaimo_File_Server.Web.Services.Ui;

/// <summary>The one rule for unsaved-change marks: a switch turned off is red, every other change yellow.</summary>
public static class ChangeMarks
{
    /// <summary>The mark of a single value.</summary>
    public static ChangeMark Of(object? saved, object? current)
        => Equals(saved, current) ? ChangeMark.None
            : saved is true && current is false ? ChangeMark.Off
            : ChangeMark.Changed;

    /// <summary>Outline class (css/app/forms.css) for a box that carries the mark itself: card, row or matrix cell.</summary>
    public static string RingClass(this ChangeMark mark) => mark switch
    {
        ChangeMark.Off => "change-ring--off",
        ChangeMark.Changed => "change-ring--changed",
        _ => "",
    };
}
