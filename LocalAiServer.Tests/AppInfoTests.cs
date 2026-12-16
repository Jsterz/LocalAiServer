using Xunit;

namespace LocalAiServer.Tests;

public sealed class AppInfoTests
{
    [Fact]
    public void ChatExportFileName_IsLocalAiServerChatTxt()
    {
        Assert.Equal("LocalAiServer-chat.txt", AppInfo.ChatExportFileName);
    }

    [Fact]
    public void SystemLogExportFileName_IsLocalAiServerSystemLog()
    {
        Assert.Equal("LocalAiServer-system.log", AppInfo.SystemLogExportFileName);
    }
}
