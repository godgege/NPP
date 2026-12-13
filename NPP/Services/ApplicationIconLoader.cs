using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.ApplicationModel.Resources;
using NPP.Models;
using Serilog;
using Windows.ApplicationModel;

namespace NPP.Services;

internal static partial class ApplicationIconLoader
{
    private const int IconSize = 64;
    private static readonly SemaphoreSlim LoadingSlots = new(2);

    public static async Task<BitmapImage?> LoadAsync(InstalledApp? app, string fallbackPath, bool lightBackground)
    {
        var executablePath = app?.LaunchTarget?.ExecutablePath ?? app?.ExePath ?? fallbackPath;
        var appUserModelId = app?.LaunchTarget?.AppUserModelId;
        var location = app?.IconLocation;
        if (location is null && appUserModelId is null && string.IsNullOrEmpty(executablePath))
            return null;

        await LoadingSlots.WaitAsync();
        try
        {
            var bytes = await Task.Run(async () =>
            {
                if (appUserModelId is not null &&
                    await ReadPackagedLogoAsync(appUserModelId, app?.PackageLogoResource, lightBackground) is { } logo)
                    return logo;

                return (location is { } icon ? ReadFileIcon(icon.Path, icon.Index) : null)
                    ?? ReadFileIcon(executablePath, 0);
            });

            if (bytes is null)
                return null;

            using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            var image = new BitmapImage { DecodePixelWidth = IconSize, DecodePixelType = DecodePixelType.Physical };
            await image.SetSourceAsync(stream);
            return image;
        }
        catch (Exception exception)
        {
            Log.Debug(exception, "Unable to load application icon for {Application}", app?.Name ?? executablePath);
            return null;
        }
        finally
        {
            LoadingSlots.Release();
        }
    }

    private static async Task<byte[]?> ReadPackagedLogoAsync(string appUserModelId, string? logoResource, bool lightBackground)
    {
        try
        {
            var appInfo = AppInfo.GetFromAppUserModelId(appUserModelId);
            if (appInfo is null)
                return null;
            if (!string.IsNullOrWhiteSpace(logoResource) &&
                ReadThemedPackageLogo(appInfo, logoResource, lightBackground) is { } themedLogo)
                return themedLogo;

            var logo = appInfo.DisplayInfo.GetLogo(new(IconSize, IconSize));
            if (logo is null)
                return null;

            using var source = (await logo.OpenReadAsync()).AsStreamForRead();
            using var bitmap = new Bitmap(source);
            return EncodeIconPng(bitmap);
        }
        catch (Exception exception)
        {
            Log.Debug(exception, "Unable to read packaged application logo for {AppUserModelId}", appUserModelId);
            return null;
        }
    }

    private static byte[]? ReadThemedPackageLogo(AppInfo appInfo, string logoResource, bool lightBackground)
    {
        try
        {
            var indexPath = Path.Combine(appInfo.Package.InstalledPath, "resources.pri");
            if (!File.Exists(indexPath))
                return null;

            var resources = new ResourceManager(indexPath);
            var context = resources.CreateResourceContext();
            var alternateForm = lightBackground ? "lightunplated" : "unplated";
            context.QualifierValues["TargetSize"] = IconSize.ToString(CultureInfo.InvariantCulture);
            context.QualifierValues["AlternateForm"] = alternateForm;
            var key = "Files/" + logoResource.Replace('\\', '/');
            var candidate = resources.MainResourceMap.TryGetValue(key, context);
            // MRT can return a default asset when the package has no matching alternate form.
            if (candidate?.Kind != ResourceCandidateKind.FilePath ||
                !candidate.QualifierValues.TryGetValue("AlternateForm", out var matchedForm) ||
                !string.Equals(alternateForm, matchedForm, StringComparison.OrdinalIgnoreCase))
                return null;

            using var bitmap = new Bitmap(candidate.ValueAsString);
            return EncodeIconPng(bitmap);
        }
        catch (Exception exception)
        {
            Log.Debug(exception, "Unable to read themed application logo {LogoResource}", logoResource);
            return null;
        }
    }

    private static Rectangle GetVisibleBounds(Bitmap bitmap)
    {
        var left = bitmap.Width;
        var top = bitmap.Height;
        var right = 0;
        var bottom = 0;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).A == 0)
                    continue;

                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x + 1);
                bottom = y + 1;
            }
        }

        return right == 0 ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static byte[]? ReadFileIcon(string path, int index)
    {
        if (!Path.IsPathFullyQualified(path))
            return null;

        var result = SHDefExtractIcon(path, index, 0, out var handle, IntPtr.Zero, IconSize);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            if (result != 0)
                return null;

            using var icon = Icon.FromHandle(handle);
            using var bitmap = icon.ToBitmap();
            return EncodeIconPng(bitmap);
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static byte[]? EncodeIconPng(Bitmap bitmap)
    {
        var bounds = GetVisibleBounds(bitmap);
        if (bounds.IsEmpty)
            return null;

        using var cropped = bounds.Size == bitmap.Size ? null : bitmap.Clone(bounds, PixelFormat.Format32bppArgb);
        using var bytes = new MemoryStream();
        (cropped ?? bitmap).Save(bytes, ImageFormat.Png);
        return bytes.ToArray();
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHDefExtractIconW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHDefExtractIcon(string path, int index, uint flags, out IntPtr largeIcon,
        IntPtr smallIcon, uint size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
