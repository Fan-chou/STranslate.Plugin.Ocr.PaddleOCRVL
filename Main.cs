using CommunityToolkit.Mvvm.ComponentModel;
using STranslate.Plugin.Ocr.PaddleOCRVL.View;
using STranslate.Plugin.Ocr.PaddleOCRVL.ViewModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Controls;

namespace STranslate.Plugin.Ocr.PaddleOCRVL;

public partial class Main : ObservableObject, IOcrPlugin, ILlm
{
    private Control? _settingUi;
    private SettingsViewModel? _viewModel;
    private Settings Settings { get; set; } = null!;
    private IPluginContext Context { get; set; } = null!;

    public IEnumerable<LangEnum> SupportedLanguages => Enum.GetValues<LangEnum>();

    public ObservableCollection<Prompt> Prompts { get; set; } = [];

    public Prompt? SelectedPrompt
    {
        get => Prompts.FirstOrDefault(p => p.IsEnabled);
        set => SelectPrompt(value);
    }

    public void SelectPrompt(Prompt? prompt)
    {
        if (prompt == null) return;

        foreach (var p in Prompts)
        {
            p.IsEnabled = p == prompt;
        }

        OnPropertyChanged(nameof(SelectedPrompt));

        Settings.Prompts = [.. Prompts.Select(p => p.Clone())];
        Context.SaveSettingStorage<Settings>();
    }

    public Control GetSettingUI()
    {
        _viewModel ??= new SettingsViewModel(Context, Settings, this);
        _settingUi ??= new SettingsView { DataContext = _viewModel };
        return _settingUi;
    }

    public void Init(IPluginContext context)
    {
        Context = context;
        Settings = context.LoadSettingStorage<Settings>();
        Settings.Prompts.ForEach(Prompts.Add);
    }

    public void Dispose() => _viewModel?.Dispose();

    public string? GetLanguage(LangEnum langEnum) => null;

    public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
    {
        var url = UrlHelper.BuildFinalUrl(Settings.Url, "/v1/chat/completions", UrlPathMatchRule.Strict);

        var model = Settings.Model.Trim();
        model = string.IsNullOrEmpty(model) ? "selfllm-ocr" : model;

        // 根据 UseSpotting 选择 prompt
        var prompt = Settings.UseSpotting ? "Spotting" : "OCR:";

        // 构建 OpenAI vision 格式请求体
        var temperature = Math.Clamp(Settings.Temperature, 0, 2);
        var content = new
        {
            model,
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "image_url",
                            image_url = new
                            {
                                url = $"data:image/png;base64,{Convert.ToBase64String(request.ImageData)}"
                            }
                        },
                        new
                        {
                            type = "text",
                            text = prompt
                        }
                    }
                }
            },
            temperature,
            max_tokens = Settings.MaxTokens
        };

        var options = new Options();
        if (!string.IsNullOrWhiteSpace(Settings.ApiKey))
        {
            options.Headers = new Dictionary<string, string>
            {
                { "Authorization", "Bearer " + Settings.ApiKey }
            };
        }

        var response = await Context.HttpService.PostAsync(url, content, options, cancellationToken);
        var parsedData = JsonNode.Parse(response);
        var responseContent = parsedData?["choices"]?[0]?["message"]?["content"]?.ToString()
            ?? throw new Exception($"No data\nRaw: {response}");

        if (Settings.UseSpotting)
            return ParseSpottingResult(responseContent, request);
        else
            return ParseOcrResult(responseContent);
    }

    /// <summary>
    /// 解析 Spotting 模式结果：文字 + 8 个 LOC token → 带坐标的 OcrResult
    /// </summary>
    private OcrResult ParseSpottingResult(string content, OcrRequest request)
    {
        var result = new OcrResult();
        var locPattern = new Regex(@"<\|LOC_(\d+)\|>");

        foreach (var line in content.Split('\n'))
        {
            var trimmedLine = line.Trim();
            if (string.IsNullOrEmpty(trimmedLine)) continue;

            var matches = locPattern.Matches(trimmedLine);
            if (matches.Count < 8) continue;

            // 提取文字部分（LOC token 之前的内容）
            var text = locPattern.Replace(trimmedLine, "").Trim();
            if (string.IsNullOrEmpty(text)) continue;

            // 提取 8 个坐标值
            var coords = matches.Take(8).Select(m => int.Parse(m.Groups[1].Value)).ToList();

            // 4 个角点: (x1,y1) (x2,y2) (x3,y3) (x4,y4)
            var boxPoints = new List<BoxPoint>
            {
                new(coords[0], coords[1]),  // 左上
                new(coords[2], coords[3]),  // 右上
                new(coords[4], coords[5]),  // 右下
                new(coords[6], coords[7]),  // 左下
            };

            result.OcrContents.Add(new OcrContent
            {
                Text = text,
                BoxPoints = DenormalizeCoords(boxPoints, request)
            });
        }

        return result.OcrContents.Count > 0
            ? result
            : new OcrResult { IsSuccess = false, ErrorMessage = "未检测到文字" };
    }

    /// <summary>
    /// 解析 OCR: 模式结果：纯 Markdown 文本
    /// </summary>
    private static OcrResult ParseOcrResult(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new OcrResult { IsSuccess = false, ErrorMessage = "未检测到文字" };

        var result = new OcrResult();
        foreach (var line in content.Split('\n'))
        {
            result.OcrContents.Add(new OcrContent { Text = line });
        }
        return result;
    }

    /// <summary>
    /// LOC 千分比坐标 → 像素坐标反归一化
    /// PaddleOCR-VL 输出的 LOC 值为 0~999 归一化坐标，需映射回实际像素
    /// </summary>
    private static List<BoxPoint> DenormalizeCoords(List<BoxPoint> locPoints, OcrRequest request)
    {
        // 获取原始图片尺寸
        var (imgW, imgH) = GetImageDimensions(request.ImageData);
        if (imgW <= 0 || imgH <= 0)
            return locPoints; // 无法获取尺寸，返回原始坐标

        // LOC 值范围为 0~999，直接按比例映射到像素坐标
        return locPoints.Select(p => new BoxPoint(
            (int)((double)p.X * imgW / 1000),
            (int)((double)p.Y * imgH / 1000)
        )).ToList();
    }

    /// <summary>
    /// 从 PNG/JPEG 字节数据获取图片尺寸
    /// </summary>
    private static (int Width, int Height) GetImageDimensions(byte[] imageData)
    {
        try
        {
            using var ms = new MemoryStream(imageData);
            using var img = System.Drawing.Image.FromStream(ms, false, false);
            return (img.Width, img.Height);
        }
        catch
        {
            return (0, 0);
        }
    }
}
