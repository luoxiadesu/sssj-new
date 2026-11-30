using System.Reflection;
using System.Text.Json.Nodes;
using SssjServer.Core;
using Xunit;
namespace SssjServer.Game.Tests;
public class HeadTouchNoticeTests
{
    [Fact]
    public void BothAnnouncementFormatsDescribeFiveSecondRecoveryAndKeepSignature()
    {
        const string note = "摸头次数调整为每 5 秒恢复 1 次，达到次数上限后停止恢复。";
        object Invoke(string name) => typeof(BootstrapHttpServer).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
        var notice = (JsonObject)Invoke("Notice");
        var content = notice["notices"]![0]!["content"]!.GetValue<string>();
        Assert.Contains(note, content);
        Assert.Contains("制作人：SteveS，勿擅自转发", content);
        Assert.Empty((JsonArray)notice["LoginNotice"]!);
        var html = (string)Invoke("NoticeHtml");
        Assert.Contains(note, html);
        Assert.Contains("制作人：SteveS，勿擅自转发", html);
    }
}
