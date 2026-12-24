using InfoPanel.KeyboardLayerViewer.Models;
using InfoPanel.KeyboardLayerViewer.Services;
using InfoPanel.Plugins;
using InfoPanel.Plugins.Graphics;
using Serilog;
using SkiaSharp;

namespace InfoPanel.KeyboardLayerViewer
{

    public class KeyboardLayerViewer : BasePlugin, IPluginConfigurable, IPluginImageProvider, IDisposable
    {
        private static readonly ILogger Logger = Log.ForContext<KeyboardLayerViewer>();
        private static readonly ILogger PluginLogger = new DynamicLogLevelFilter(Logger);
        private static readonly int ImageWidth = 480;
        private static readonly int ImageHeight = 300;
        public IReadOnlyList<PluginImageDescriptor> ImageDescriptors { get; } = [ 
            new PluginImageDescriptor("Keyboard", "Keyboard", ImageWidth, ImageHeight),
            new PluginImageDescriptor("KeyboardLeft", "Keyboard Left", ImageWidth, ImageHeight),
            new PluginImageDescriptor("KeyboardRight", "Keyboard Right", ImageWidth, ImageHeight),
        ];
        private IReadOnlyDictionary<string, IPluginImageWriter>? _writers;

        private uint LayerCounts { get; set; } = 6;
        private static string DefaultPicturePath { get; } = "Assets";
        private string _configImagePath = Path.Combine(Path.GetDirectoryName(typeof(KeyboardLayerViewer).Assembly.Location)!, DefaultPicturePath);
        private string ConfigImagePrefix { get; set; } = "Corne_";
        private string LogLevel { get; set; } = "Information";
        private HookKeyboardLayers HookKeyboardLayers { get; set; } = new HookKeyboardLayers();

        private Dictionary<string, SKBitmap> KeyboardPictures { get; set; } = new Dictionary<string, SKBitmap>(StringComparer.OrdinalIgnoreCase);
        private bool Initialized { get; set; } = false;
        private int lastLayer = -1; // 前回のレイヤー状態
        private bool lastShiftPressed;

        private TimeSpan _updateInterval = TimeSpan.FromSeconds(0.1);
        public override TimeSpan UpdateInterval => _updateInterval;

        private Task? _hookTask;


        public KeyboardLayerViewer() : base("KeyboardLayerViewer", "KeyboardLayerViewer", "Provide the keyboard layer viewer.")
        {
            PluginLogger.VerboseWithMethod();
        }

        public void OnImageBuffersReady(IReadOnlyDictionary<string, IPluginImageWriter> writers)
        {
            PluginLogger.VerboseWithMethod();
            _writers = writers;
            lastLayer = -1;
        }

        public IReadOnlyList<PluginConfigProperty> ConfigProperties =>
        [
            new PluginConfigProperty
            {
                Key = "LayerCounts",
                DisplayName = "Layer Counts",
                Description = "Set the number of keyboard layers.",
                Type = PluginConfigType.Integer,
                MinValue = 1,
                MaxValue = 12,
                Step = 1,
                Value = LayerCounts
            },
            new PluginConfigProperty
            {
                Key = "ConfigImagePath",
                DisplayName = "Image Path",
                Description = @"The path to the default images. (default: C:\ProgramData\InfoPanel\plugins\InfoPanel.KeyboardLayerViewer\Assets)",
                Type = PluginConfigType.String,
                Value = _configImagePath
            },
            new PluginConfigProperty
            {
                Key = "Prefix",
                DisplayName = "Image Prefix",
                Description = @"The prefix for the default images. (default: Corne_)",
                Type = PluginConfigType.String,
                Value = ConfigImagePrefix
            },
            new PluginConfigProperty
            {
                Key = "LogLevel",
                DisplayName = "Logging Level",
                Description = "Change the log output level.",
                Type = PluginConfigType.Choice,
                Value = LogLevel,
                Options = ["Fatal", "Error", "Warning", "Information", "Debug", "Verbose"]
            }
        ];

        public void ApplyConfig(string key, object? value)
        {
            PluginLogger.VerboseWithMethod();
            switch (key)
            {
                case "LayerCounts":
                    LayerCounts = Convert.ToUInt32(value);
                    HookKeyboardLayers.MaxLayer = (int)LayerCounts;
                    break;
                case "ConfigImagePath":
                    _configImagePath = value as string ?? _configImagePath;
                    break;
                case "Prefix":
                    ConfigImagePrefix = value as string ?? ConfigImagePrefix;
                    break;
                case "LogLevel":
                    LogLevel = value as string ?? LogLevel;
                    DynamicLogLevelFilter.GlobalPluginLevel = Models.LogLevel.GetLogLogEventLevel(LogLevel);
                    break;
            }

            // 画像ファイルの読み込み
            var imageFiles = new DirectoryInfo(_configImagePath);
            if (!imageFiles.Exists)
            {
                PluginLogger.Warning("The specified image path does not exist: {path}", _configImagePath);
                return;
            }
            Dictionary<string, SKBitmap> keyboardPictures = new Dictionary<string, SKBitmap>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in imageFiles.GetFiles($"{ConfigImagePrefix}*.png"))
            {
                try
                {
                    using var stream = file.OpenRead();
                    // デコードした元画像は一時オブジェクトなので using で自動解放する
                    using var originalBitmap = SKBitmap.Decode(stream);
                    if (originalBitmap == null)
                    {
                        PluginLogger.Warning("Failed to load image: {file}", file.FullName);
                        continue;
                    }

                    // 指定サイズにリサイズした新しい SKBitmap を生成
                    var targetInfo = new SKImageInfo(ImageWidth, ImageHeight, originalBitmap.ColorType, originalBitmap.AlphaType);
                    var resizedBitmap = originalBitmap.Resize(targetInfo, SKSamplingOptions.Default);

                    if (resizedBitmap != null)
                    {
                        // 既に同じキーが存在する場合は古い画像を解放してから上書き
                        if (keyboardPictures.TryGetValue(file.Name, out var oldBitmap))
                        {
                            oldBitmap.Dispose();
                        }

                        keyboardPictures[file.Name] = resizedBitmap;
                        PluginLogger.Debug("Loaded and resized image: {file}", file.FullName);
                    }
                    else
                    {
                        PluginLogger.Warning("Failed to resize image: {file}", file.FullName);
                    }
                }
                catch (Exception ex)
                {
                    PluginLogger.Error(ex, "Error loading image: {file}", file.FullName);
                }
            }
            KeyboardPictures = keyboardPictures;

            Initialized = true;
        }

        public override void Initialize()
        {
            PluginLogger.VerboseWithMethod();
        }

        public override void Load(List<IPluginContainer> containers)
        {
            PluginLogger.VerboseWithMethod();
        }

        public override Task UpdateAsync(CancellationToken cancellationToken)
        {
            PluginLogger.VerboseWithMethod();

            if (! Initialized)
            {
                return Task.CompletedTask; ;
            }

            // タスクが未開始、または完了（エラー終了等）している場合のみバックグラウンドで開始
            if (_hookTask is null || _hookTask.IsCompleted)
            {
                // await しないことで UpdateAsync をブロックしない
                _hookTask = HookKeyboardLayers.StartAsync(cancellationToken);
            }

            var (currentLayer, shiftPressed) = HookKeyboardLayers.CurrentDisplayState;
            if (currentLayer != lastLayer || shiftPressed != lastShiftPressed)
            {
                string shiftPrefix = shiftPressed ? "shift_" : string.Empty;
                DrawPictureToWriter("KeyboardLeft", $"{ConfigImagePrefix}{shiftPrefix}left_layer{currentLayer}.png");
                DrawPictureToWriter("KeyboardRight", $"{ConfigImagePrefix}{shiftPrefix}right_layer{currentLayer}.png");
                DrawPictureToWriter("Keyboard", $"{ConfigImagePrefix}{shiftPrefix}layer{currentLayer}.png");
                lastLayer = currentLayer;
                lastShiftPressed = shiftPressed;
            }
            return Task.CompletedTask;
        }

        // 指定した出力先ID（例: "KeyboardLeft"）に、指定した画像ファイル名を描画するヘルパーメソッド
        private void DrawPictureToWriter(string targetWriterId, string pictureKey)
        {
            PluginLogger.VerboseWithMethod();
            if (_writers is null || !_writers.TryGetValue(targetWriterId, out var writer))
            {
                Logger.Warning("Writer not found for ID: {writerId}", targetWriterId);
                return;
            }

            // 事前ロード済みの SKBitmap をディクショナリから取得（なければプレースホルダー画像を生成して登録）
            if (!KeyboardPictures.TryGetValue(pictureKey, out var sourceBitmap))
            {
                var fullPath = Path.Combine(_configImagePath, pictureKey);
                Logger.Warning("Image not found. Generating placeholder image for: {path}", fullPath);

                sourceBitmap = CreateMissingImagePlaceholder(fullPath);
                KeyboardPictures[pictureKey] = sourceBitmap;
            }

            // 出力先ライターの Bitmap に対してキャンバスを作成して描き写す
            using (var canvas = new SKCanvas(writer.Bitmap))
            {
                canvas.Clear(SKColors.Transparent); // 透過PNGに備えて前のフレームを消去
                canvas.DrawBitmap(sourceBitmap, 0, 0);
            }

            // 描画完了を InfoPanel に通知
            writer.Invalidate();
        }

        // 存在しない画像パスを表示するプレースホルダー SKBitmap を生成する
        private static SKBitmap CreateMissingImagePlaceholder(string missingPath)
        {
            PluginLogger.VerboseWithMethod();
            var bitmap = new SKBitmap(ImageWidth, ImageHeight);
            using var canvas = new SKCanvas(bitmap);

            // 背景と警告枠を描画
            canvas.Clear(new SKColor(30, 30, 30, 220));
            using var borderPaint = new SKPaint
            {
                Color = SKColors.OrangeRed,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3,
                IsAntialias = true
            };
            canvas.DrawRect(2, 2, ImageWidth - 4, ImageHeight - 4, borderPaint);

            // タイトル描画
            using var titleFont = new SKFont(SKTypeface.Default, 20);
            using var titlePaint = new SKPaint { Color = SKColors.OrangeRed, IsAntialias = true };
            canvas.DrawText("Image Not Found:", 16, 36, titleFont, titlePaint);

            // 長いパスが枠からはみ出さないように折り返して描画
            using var pathFont = new SKFont(SKTypeface.Default, 15);
            using var pathPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };

            float y = 68;
            float maxWidth = ImageWidth - 32;
            var currentLine = "";

            foreach (char ch in missingPath)
            {
                var testLine = currentLine + ch;
                if (pathFont.MeasureText(testLine) > maxWidth && currentLine.Length > 0)
                {
                    canvas.DrawText(currentLine, 16, y, pathFont, pathPaint);
                    y += 22;
                    currentLine = ch.ToString();
                }
                else
                {
                    currentLine = testLine;
                }
            }
            if (currentLine.Length > 0)
            {
                canvas.DrawText(currentLine, 16, y, pathFont, pathPaint);
            }

            return bitmap;
        }

        public override void Update()
        {
            PluginLogger.VerboseWithMethod();
            throw new NotImplementedException();
        }

        public override void Close()
        {
            PluginLogger.VerboseWithMethod();
            Dispose();
        }

        public void Dispose()
        {
            PluginLogger.VerboseWithMethod();
            foreach(var bitmap in KeyboardPictures.Values)
            {
                bitmap.Dispose();
            }
            HookKeyboardLayers.Dispose();
        }
    }
}

