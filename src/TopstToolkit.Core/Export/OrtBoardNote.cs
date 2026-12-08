using TopstToolkit.Core.Board;
using TopstToolkit.Core.Text;

namespace TopstToolkit.Core.Export;

/// <summary>What the line under the ONNX Runtime commands of 7 내보내기 is about.</summary>
public enum OrtBoardNoteKind
{
    /// <summary>No board is connected, or the connected one has not answered yet: what any board needs.</summary>
    Needs,
    /// <summary>The connected board has no ONNX Runtime a program can use.</summary>
    Missing,
    /// <summary>
    /// The connected board has it from an app before provider 0.4.0: a program would have to register the provider itself,
    /// which the lines the app shows no longer do (<see cref="BoardOrtState.Auto"/>).
    /// </summary>
    Outdated,
    /// <summary>The connected board has it.</summary>
    Ready,
}

/// <summary>
/// The line under the ONNX Runtime commands of 7 내보내기 (docs/mockups/mockup-onnxruntime.html ①): whether the board
/// the app is connected to can run the exported model, and where to install what is missing.
/// </summary>
/// <param name="Text">The sentence.</param>
/// <param name="Link">The words that lead to 보드 › 유틸리티; empty when there is nothing to install.</param>
public sealed record OrtBoardNote(OrtBoardNoteKind Kind, string Text, string Link)
{
    /// <summary>Where the app installs ONNX Runtime on a board.</summary>
    public const string UtilitiesLink = "보드 › 유틸리티에서 설치";
    /// <summary>Where the app puts a new provider in the place of an old one.</summary>
    public const string UpdateLink = "보드 › 유틸리티에서 업데이트";

    /// <param name="boardName">The connected board's name (may be empty); null when no board is connected.</param>
    /// <param name="state">What that board said it has of ONNX Runtime; null when it was not asked or did not answer.</param>
    public static OrtBoardNote For(string? boardName, BoardOrtState? state)
    {
        // nothing is said about a board that did not say it itself
        if (boardName is null || state is null)
            return new(OrtBoardNoteKind.Needs, OrtExample.BoardNeeds, UtilitiesLink);
        var board = boardName.Trim() is { Length: > 0 } name ? $"연결된 보드({name})" : "연결된 보드";
        // half an install (the folder without the app's Python, or not linked) is no install: 보드 › 유틸리티 offers [설치] for it too
        if (!state.Usable)
            return new(OrtBoardNoteKind.Missing, $"{board}에 ONNX Runtime이 없어요.", UtilitiesLink);
        // the lines above name the provider only; an install from before the app's Python registered it does not run them
        if (!state.Auto)
            return new(OrtBoardNoteKind.Outdated, $"{board}의 NPU 실행 공급자를 업데이트해야 해요.", UpdateLink);
        var what = state.Version?.Trim() is { Length: > 0 } version ? "ONNX Runtime " + Korean.VersionSubject(version) : "ONNX Runtime이";
        return new(OrtBoardNoteKind.Ready, $"{board}에 {what} 있어요.", "");
    }
}
