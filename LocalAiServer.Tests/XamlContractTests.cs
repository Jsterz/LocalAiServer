using System;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using System.Xml.Linq;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// XML contract tests for ChatView.xaml: verify the message list is set up
/// for row virtualization with recycling, and that content scrolling is
/// enabled on its ScrollViewer, without needing a desktop STA session.
/// </summary>
public sealed class XamlContractTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly XDocument ChatView = XDocument.Load(FindChatViewPath());

    [Fact]
    public void ChatScroll_EnablesContentScrolling()
    {
        var scroll = RequireNamedElement("ChatScroll");
        var value = AttachedPropertyValue(
            scroll,
            typeof(ScrollViewer),
            ScrollViewer.CanContentScrollProperty.Name);

        Assert.Equal("True", value, ignoreCase: true);
    }

    [Fact]
    public void MessagesList_EnablesVirtualizationAndRecycling()
    {
        var list = RequireNamedElement("MessagesList");

        var isVirtualizing = AttachedPropertyValue(
            list,
            typeof(VirtualizingPanel),
            VirtualizingPanel.IsVirtualizingProperty.Name);
        Assert.Equal("True", isVirtualizing, ignoreCase: true);

        var mode = AttachedPropertyValue(
            list,
            typeof(VirtualizingPanel),
            VirtualizingPanel.VirtualizationModeProperty.Name);
        Assert.NotNull(mode);
        Assert.Equal(VirtualizationMode.Recycling, Enum.Parse<VirtualizationMode>(mode!, ignoreCase: true));
    }

    [Fact]
    public void MessagesList_UsesVirtualizingStackPanel()
    {
        var list = RequireNamedElement("MessagesList");

        var itemsPanel = list.Element(Presentation + "ItemsControl.ItemsPanel");
        Assert.NotNull(itemsPanel);

        var template = itemsPanel!.Element(Presentation + "ItemsPanelTemplate");
        Assert.NotNull(template);
        Assert.Contains(template!.Elements(), element => element.Name.LocalName == nameof(VirtualizingStackPanel));
    }

    [Fact]
    public void AttachmentList_DoesNotEnableVirtualization()
    {
        var list = RequireNamedElement("AttachmentList");

        Assert.Null(AttachedPropertyValue(
            list,
            typeof(VirtualizingPanel),
            VirtualizingPanel.IsVirtualizingProperty.Name));
    }

    private static XElement RequireNamedElement(string name)
    {
        var element = ChatView.Descendants()
            .FirstOrDefault(candidate => (string?)candidate.Attribute(Xaml + "Name") == name);
        Assert.True(element is not null, $"ChatView.xaml must define an element named {name}.");
        return element!;
    }

    /// <summary>
    /// Reads an attached-property attribute using the WPF owner type and
    /// dependency-property name. XAML may spell it qualified with the owner
    /// type (VirtualizingPanel.IsVirtualizing) or unqualified when the owner
    /// is the element itself (ScrollViewer.CanContentScroll on ScrollViewer).
    /// </summary>
    private static string? AttachedPropertyValue(XElement element, Type owner, string propertyName)
    {
        var qualifiedName = owner.Name + "." + propertyName;
        return element.Attributes()
            .Where(attribute => !attribute.IsNamespaceDeclaration)
            .FirstOrDefault(attribute =>
                string.Equals(attribute.Name.LocalName, qualifiedName, StringComparison.Ordinal)
                || (string.Equals(attribute.Name.LocalName, propertyName, StringComparison.Ordinal)
                    && string.Equals(element.Name.LocalName, owner.Name, StringComparison.Ordinal)))
            ?.Value;
    }

    private static string FindChatViewPath()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LocalAiServer.csproj")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                $"LocalAiServer.csproj was not found in any parent directory of {AppContext.BaseDirectory}.");
        }

        return Path.Combine(directory.FullName, "ChatView.xaml");
    }
}
