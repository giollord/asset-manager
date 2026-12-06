using AssetManager.Shared.Components;
using AssetManager.Shared.Services;
using Bunit;
using ImageMagick;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace AssetManager.Tests.Ui;

/// <summary>Spec asset-previews "Small images shown enlarged" (design D9).</summary>
public class SmallImageTests : BunitContext
{
    private static string DataUrl(int width, int height, MagickFormat format, string mime)
    {
        using var image = new MagickImage(MagickColors.Red, (uint)width, (uint)height) { Format = format };
        return $"data:{mime};base64,{Convert.ToBase64String(image.ToByteArray())}";
    }

    [Theory]
    [InlineData(MagickFormat.Png, "image/png")]
    [InlineData(MagickFormat.Gif, "image/gif")]
    [InlineData(MagickFormat.Bmp, "image/bmp")]
    [InlineData(MagickFormat.Jpeg, "image/jpeg")]
    [InlineData(MagickFormat.WebP, "image/webp")]
    public void Reads_the_size_from_the_header(MagickFormat format, string mime)
    {
        Assert.Equal((16, 8), PreviewImage.Size(DataUrl(16, 8, format, mime)));
        Assert.Equal((300, 700), PreviewImage.Size(DataUrl(300, 700, format, mime)));
    }

    [Fact]
    public void Lossless_and_extended_webp_headers()
    {
        using var lossless = new MagickImage(MagickColors.Red, 13, 5) { Format = MagickFormat.WebP };
        lossless.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
        Assert.Equal((13, 5), PreviewImage.Size(lossless.ToByteArray()));
        using var alpha = new MagickImage(MagickColors.Transparent, 9, 7) { Format = MagickFormat.WebP };
        Assert.Equal((9, 7), PreviewImage.Size(alpha.ToByteArray()));
        Assert.Null(PreviewImage.Size("data:image/png;base64,AAAA"));
        Assert.Null(PreviewImage.Size("blob:https://x/1"));
    }

    /// <summary>Scenario "Non-square small sprite": 16×8 in the 528×320 details preview fills the width, pixelated.</summary>
    [Fact]
    public void Small_sprite_in_the_details_preview_is_pixelated()
    {
        Assert.Equal(PreviewImage.Pixelated, PreviewImage.Class(DataUrl(16, 8, MagickFormat.Png, "image/png"), 528, 320));
        Assert.Equal(PreviewImage.Fill, PreviewImage.Class(DataUrl(1024, 512, MagickFormat.Png, "image/png"), 528, 320));
    }

    private IRenderedComponent<AssetCard> Card(string url)
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
        return Render<AssetCard>(p => p
            .Add(c => c.AssetId, 1)
            .Add(c => c.Name, "tile")
            .Add(c => c.Type, AssetManager.Core.Domain.AssetType.Image)
            .Add(c => c.PreviewUrl, _ => Task.FromResult<string?>(url)));
    }

    /// <summary>Scenario "8×8 tile on a card".</summary>
    [Fact]
    public void Tiny_tile_on_a_card_is_scaled_up_with_sharp_pixels()
    {
        var card = Card(DataUrl(8, 8, MagickFormat.Png, "image/png"));

        var img = card.WaitForElement(".asset-card-image");
        Assert.Contains("preview-image", img.ClassList);
        Assert.Contains("preview-pixelated", img.ClassList);
    }

    /// <summary>Scenario "Large image unaffected".</summary>
    [Fact]
    public void Large_image_on_a_card_is_scaled_down_smoothly()
    {
        var card = Card(DataUrl(512, 512, MagickFormat.WebP, "image/webp"));

        var img = card.WaitForElement(".asset-card-image");
        Assert.Contains("preview-image", img.ClassList);
        Assert.DoesNotContain("preview-pixelated", img.ClassList);
    }
}
