using TopstToolkit.App.Controls;

namespace TopstToolkit.App.Services;

/// <summary>One line of the box in a confirm dialog: "지워요 · 모델 사본 · 설정 · 빌드 결과 · 52 MB".</summary>
/// <param name="Label">Short, what the line is about ("지워요", "그대로예요").</param>
/// <param name="Detail">A path or a name under the text, in the code font; empty for none.</param>
public sealed record ConfirmFact(string Label, string Text, string Detail = "")
{
    public bool HasText => Text.Length > 0;
    public bool HasDetail => Detail.Length > 0;
}

/// <summary>
/// A question before something that cannot be undone or that changes a lot (<see cref="DialogService.Confirm(ConfirmRequest)"/>):
/// what happens, what goes and what stays, and the verb on the button. The app draws it in its own look
/// (<c>Dialogs\ConfirmWindow</c>), not as a Windows message box.
/// </summary>
/// <param name="Title">The question: "‘yolo26n’ 프로젝트를 지울까요?".</param>
/// <param name="Message">A sentence or two under it; empty for none.</param>
public sealed record ConfirmRequest(string Title, string Message = "")
{
    /// <summary>The verb on the button that goes ahead: "지우기", "다시 시작".</summary>
    public string ConfirmText { get; init; } = "확인";
    public string CancelText { get; init; } = "취소";

    /// <summary>Something goes for good: a red button, and Enter answers "취소".</summary>
    public bool Danger { get; init; }

    /// <summary>The picture in the circle; a bin for <see cref="Danger"/>, a question mark otherwise, when not given.</summary>
    public IconGlyph Glyph { get; init; } = IconGlyph.None;

    public IReadOnlyList<ConfirmFact> Facts { get; init; } = [];

    public IconGlyph Icon => Glyph != IconGlyph.None ? Glyph : Danger ? IconGlyph.Delete : IconGlyph.Help;
    public bool HasMessage => Message.Length > 0;
    public bool HasFacts => Facts.Count > 0;
}
