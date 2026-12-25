using System;
using System.IO;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class SelfTrainingUiTests
{
    private static readonly string MainWindowXaml = ReadRepoFile("MainWindow.xaml");
    private static readonly string MainWindowCode = ReadRepoFile("MainWindow.xaml.cs");

    [Fact]
    public void MainWindowXaml_HasSelfTrainingControls()
    {
        Assert.Contains("x:Name=\"SelfTrainingStartBtn\"", MainWindowXaml);
        Assert.Contains("x:Name=\"SelfTrainingStopBtn\"", MainWindowXaml);
        Assert.Contains("x:Name=\"SelfTrainingStatusText\"", MainWindowXaml);
        Assert.Contains("x:Name=\"SelfTrainingSkipMasteredCheck\"", MainWindowXaml);
        Assert.Contains("x:Name=\"SelfTrainingAllowChangesCheck\"", MainWindowXaml);
        Assert.Contains("Click=\"SelfTrainingStart_Click\"", MainWindowXaml);
        Assert.Contains("Click=\"SelfTrainingStop_Click\"", MainWindowXaml);
    }

    [Fact]
    public void MainWindowCode_WiresSelfTraining()
    {
        Assert.Contains("SelfTrainingCommand += OnSelfTrainingCommand", MainWindowCode);
        Assert.Contains("new SelfTrainingExecutor(", MainWindowCode);
        Assert.Contains("new SelfTrainingRunner(", MainWindowCode);
        Assert.Contains("new SelfTrainingProgressStore(", MainWindowCode);
        Assert.Contains("TrainingCurriculum.DefaultDrills", MainWindowCode);
        Assert.Contains("void SelfTrainingStart_Click", MainWindowCode);
        Assert.Contains("void SelfTrainingStop_Click", MainWindowCode);
        Assert.Contains("_selfTrainingExecutor?.Stop()", MainWindowCode);
    }

    private static string ReadRepoFile(string fileName)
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

        return File.ReadAllText(Path.Combine(directory.FullName, fileName));
    }
}
