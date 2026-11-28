using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Raylib_cs;
using Color = Raylib_cs.Color;

namespace O2Play
{
    public sealed class ResourceManager : IDisposable
    {
        private static readonly Dictionary<string, string> Resource = new(StringComparer.OrdinalIgnoreCase)
        {
            ["combo_number.bmp"] = "combo_number.bmp",
            ["hiteffect.bmp"] = "hiteffect.bmp",
            ["judgement.bmp"] = "judgement.bmp",
            ["playfield.bmp"] = "playfield.bmp",
            ["keydown.bmp"] = "keydown.bmp",
            ["keylight.bmp"] = "keylight.bmp",
            ["longeffect.bmp"] = "longeffect.bmp",
            ["note.bmp"] = "note.bmp",
            ["targebar_measure.bmp"] = "targebar_measure.bmp"
        };

        private readonly Dictionary<string, Texture2D> _textures = new(StringComparer.OrdinalIgnoreCase);

        public Texture2D TexPlayfield { get; private set; }
        public Texture2D TexKeyDown { get; private set; }
        public Texture2D TexNote { get; private set; }
        public Texture2D TexCombo { get; private set; }
        public Texture2D TexHitEffect { get; private set; }
        public Texture2D TexLongEffect { get; private set; }
        public Texture2D TexJudgement { get; private set; }
        public Texture2D TexLight { get; private set; }
        public Texture2D TexTargetBar { get; private set; }

        public void LoadGameAssets()
        {
            TexPlayfield = LoadTexture("playfield.bmp", false);
            TexKeyDown = LoadTexture("keydown.bmp", true);
            TexLight = LoadTexture("keylight.bmp", true);
            TexNote = LoadTexture("note.bmp", true);
            TexCombo = LoadTexture("combo_number.bmp", true);
            Raylib.SetTextureFilter(TexCombo, TextureFilter.Bilinear);
            TexHitEffect = LoadTexture("hiteffect.bmp", true);
            TexLongEffect = LoadTexture("longeffect.bmp", true);
            TexJudgement = LoadTexture("judgement.bmp", true);
            Raylib.SetTextureFilter(TexJudgement, TextureFilter.Bilinear);
            TexTargetBar = LoadTexture("targebar_measure.bmp", false);
        }

        public Texture2D LoadTexture(string resourceName, bool useColorKey = true)
        {
            string targetFile = ResolveTargetAssetFile(resourceName);
            string cacheKey = $"{targetFile}_{useColorKey}";
            if (_textures.TryGetValue(cacheKey, out var cachedTex))
            {
                return cachedTex;
            }

            Stream? stream = OpenAssetStream(targetFile);
            if (stream == null)
            {
                return CreateAndCacheFallbackTexture(cacheKey, $"[Assets] Could not find asset: {resourceName}");
            }

            using (stream)
            using (var memoryStream = new MemoryStream())
            {
                stream.CopyTo(memoryStream);
                byte[] fileBytes = memoryStream.ToArray();
                string extension = NormalizeImageExtension(Path.GetExtension(targetFile));

                Raylib_cs.Image image = Raylib.LoadImageFromMemory(extension, fileBytes);
                if (!IsValidLoadedImage(image))
                {
                    if (Raylib.IsImageValid(image)) Raylib.UnloadImage(image);
                    return CreateAndCacheFallbackTexture(cacheKey, $"[Assets] Invalid or oversized image: {resourceName}");
                }

                if (useColorKey)
                {
                    Raylib.ImageFormat(ref image, PixelFormat.UncompressedR8G8B8A8);
                    ApplyColorKeyTransparency(ref image);
                }

                var texture = Raylib.LoadTextureFromImage(image);
                Raylib.UnloadImage(image);
                Raylib.SetTextureFilter(texture, TextureFilter.Point);
                _textures[cacheKey] = texture;
                return texture;
            }
        }

        private static string ResolveTargetAssetFile(string resourceName)
        {
            string fileName = Path.GetFileName(resourceName.Replace("O2Play.Assets.", ""));
            if (Resource.TryGetValue(fileName, out var mapped))
            {
                return mapped;
            }
            if (Resource.TryGetValue(fileName + ".bmp", out var mappedWithExt))
            {
                return mappedWithExt;
            }
            return fileName;
        }

        private static Stream? OpenAssetStream(string targetFile)
        {
            var assembly = Assembly.GetExecutingAssembly();
            Stream? stream = assembly.GetManifestResourceStream("O2Play.Assets." + targetFile);
            if (stream != null || string.IsNullOrWhiteSpace(targetFile) || targetFile.IndexOf('\0') >= 0 || targetFile.IndexOf(':') >= 0)
            {
                return stream;
            }

            string assetsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets"));
            string assetsRootWithSep = Path.EndsInDirectorySeparator(assetsRoot) ? assetsRoot : assetsRoot + Path.DirectorySeparatorChar;
            try
            {
                string diskPath = Path.GetFullPath(Path.Combine(assetsRoot, targetFile));
                if (diskPath.StartsWith(assetsRootWithSep, StringComparison.OrdinalIgnoreCase) && File.Exists(diskPath))
                {
                    return File.OpenRead(diskPath);
                }
            }
            catch (Exception)
            {
                // Ignore malformed paths or inaccessible disk assets; caller falls back cleanly.
            }

            return null;
        }

        private static string NormalizeImageExtension(string extension)
        {
            if (string.IsNullOrEmpty(extension)) return ".bmp";
            string normalized = extension.StartsWith('.') ? extension : "." + extension;
            return normalized.ToLowerInvariant();
        }

        private static bool IsValidLoadedImage(Raylib_cs.Image image)
        {
            return Raylib.IsImageValid(image) &&
                   image.Width > 0 &&
                   image.Height > 0 &&
                   image.Width <= 16384 &&
                   image.Height <= 16384 &&
                   (long)image.Width * image.Height <= 67_108_864L;
        }

        private Texture2D CreateAndCacheFallbackTexture(string cacheKey, string warningMessage)
        {
            Logger.Warn(warningMessage);
            var fallbackImage = Raylib.GenImageColor(1, 1, Color.White);
            var fallbackTexture = Raylib.LoadTextureFromImage(fallbackImage);
            Raylib.UnloadImage(fallbackImage);
            _textures[cacheKey] = fallbackTexture;
            return fallbackTexture;
        }

        public static void ApplyColorKeyTransparency(ref Raylib_cs.Image image)
        {
            if (image.Format != PixelFormat.UncompressedR8G8B8A8) return;

            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    Color pixel = Raylib.GetImageColor(image, x, y);

                    // O2Jam sprite sheets use pure black, chroma-green, or magenta for transparency.
                    if ((pixel.R == 0 && pixel.G == 0 && pixel.B == 0) ||
                        (pixel.G > 200 && pixel.R < 50 && pixel.B < 50) ||
                        (pixel.R == 255 && pixel.G == 0 && pixel.B == 255))
                    {
                        Raylib.ImageDrawPixel(ref image, x, y, Color.Blank);
                    }
                }
            }
        }

        public void Dispose()
        {
            foreach (var texture in _textures.Values.Where(t => t.Id > 0))
            {
                Raylib.UnloadTexture(texture);
            }
            _textures.Clear();
        }
    }
}
