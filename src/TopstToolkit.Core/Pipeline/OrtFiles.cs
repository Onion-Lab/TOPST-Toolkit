using System.Text.Json;
using TopstToolkit.Engine.Helpers;

namespace TopstToolkit.Core.Pipeline;

/// <summary>
/// What a project keeps of its ONNX Runtime form (design §11 "ONNX Runtime으로 쓰기"), in <c>out\ort\</c>: the model file
/// ONNX Runtime runs on the board (<c>&lt;name&gt;_npu.onnx</c>), the check picture as the bytes that model takes, what the
/// PC computed with it for that picture, and the answers of the helpers. Written when the user exports it; it is
/// written again on every export, so a rebuild cannot leave an old one behind in a package.
/// </summary>
public static class OrtFiles
{
    public const string ModelSuffix = "_npu.onnx";
    /// <summary>The check picture: height x width x 3 RGB bytes, row by row.</summary>
    public const string SampleInput = "sample_input.bin";
    /// <summary>What the PC computed for the check picture: a numpy file with <c>output_0</c>, <c>output_1</c> ...</summary>
    public const string SampleOutput = "sample_output.npz";
    /// <summary>The class names next to the example of a classification model, so that it can print them.</summary>
    public const string Labels = "labels.txt";
    /// <summary><c>read_enlight.py</c> for the quantized network: the layer names that connect <c>network.h</c> to the model.</summary>
    public const string Layers = "layers.json";
    /// <summary><c>ort_model.py</c>: what was written, or why nothing was.</summary>
    public const string Answer = "ort_model.json";

    public static string ModelName(string stem) => stem + ModelSuffix;

    public static OrtModelReport? LoadReport(string ortDir)
    {
        var path = Path.Combine(ortDir, Answer);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<OrtModelReport>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Why a project has no ONNX Runtime form, as a sentence for the user. <paramref name="reason"/> is the helper's word
    /// (<see cref="OrtModelReport.Reason"/>), or <c>format</c> / <c>layers</c> / <c>not-built</c> from this side.
    /// </summary>
    public static string ProblemText(string? reason) => reason switch
    {
        "not-built" => "아직 빌드하지 않았어요. 4 빌드를 먼저 끝내 주세요.",
        "format" => "ONNX 파일로 가져온 모델만 ONNX Runtime용으로 쓸 수 있어요.",
        "layers" => "빌드한 네트워크의 레이어 이름을 읽지 못했어요.",
        "input" => "RGB 사진 한 장을 받는 모델만 ONNX Runtime용으로 쓸 수 있어요.",
        "scale" => "모델이 내는 값이 너무 커서 NPU 출력을 숫자로 되돌릴 수 없어요. 학습된 가중치가 들어 있는 모델인지 확인해 주세요.",
        "compiled-behind" => "NPU 출력 뒤의 계산을 툴킷이 직접 처리하는 모델이라 아직 ONNX Runtime용으로 쓸 수 없어요.",
        "not-handed-over" => "모델의 출력을 계산하려면 NPU가 내보내지 않는 값이 필요해서 ONNX Runtime용으로 쓸 수 없어요.",
        "layout" => "NPU 출력을 원래 모델의 모양으로 바꾸는 방법을 알 수 없는 모델이에요.",
        "no-operator" => "NPU 출력이 원래 모델의 어느 연산인지 찾지 못했어요.",
        "boxes" => "박스 위치를 내는 출력이 어느 것인지 알 수 없는 모델이라 ONNX Runtime용으로 쓸 수 없어요.",
        "cancelled" => "취소했어요.",
        _ => "ONNX Runtime용 모델을 만들지 못했어요.",
    };
}
