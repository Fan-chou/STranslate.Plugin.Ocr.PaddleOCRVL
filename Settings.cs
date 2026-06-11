namespace STranslate.Plugin.Ocr.PaddleOCRVL;

public class Settings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Url { get; set; } = "http://localhost:11434";
    public string Model { get; set; } = "selfllm-ocr";
    public List<string> Models { get; set; } =
    [
        "selfllm-ocr",
        "paddleocr-vl-1.6"
    ];

    /// <summary>
    /// true: Spotting 模式（带坐标，支持选区高亮）
    /// false: OCR: 模式（纯 Markdown 输出）
    /// </summary>
    public bool UseSpotting { get; set; } = true;

    public double Temperature { get; set; } = 0.0;
    public int MaxTokens { get; set; } = 4096;
    public int TimeoutSeconds { get; set; } = 30;

    public List<Prompt> Prompts { get; set; } =
    [
        new("定位识别 (Spotting)",
        [
            new PromptItem("user", "Spotting")
        ], true),
        new("排版识别 (OCR)",
        [
            new PromptItem("user", "OCR:")
        ], false),
    ];
}
