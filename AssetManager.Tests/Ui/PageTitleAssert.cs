using AssetManager.Shared.Components;
using Bunit;

namespace AssetManager.Tests.Ui;

/// <summary>Spec "Page title in the app bar": a page sets its title for the app bar and has no title heading of its own.</summary>
internal static class PageTitleAssert
{
    public static void TitleInAppBarOnly<T>(IRenderedComponent<T> page, string title) where T : class, Microsoft.AspNetCore.Components.IComponent
    {
        Assert.Equal(title, ((IRenderedComponent<Microsoft.AspNetCore.Components.IComponent>)page).FindComponent<AppPageTitle>().Instance.Title);
        Assert.Empty(page.FindAll("h4"));
    }
}
