using System.IO;
using System.Text.Json;
using NetGuardian.App.Mcp;
using NetGuardian.App.Presentation;
using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.App.Tests;

public sealed class ExperimentQueriesAdviceTests
{
    [Theory]
    [InlineData("BitrateMbps","14 Mbps","30 Mbps")]
    [InlineData("TargetFps","90 fps","144 fps")]
    [InlineData("Resolution","1920×1080","2560×1440")]
    [InlineData("Screens","单屏","双屏")]
    public void 四类设置都只允许试用实测组合且可反向核对(string variable,string target,string original)
    {
        var directory=Directory.CreateTempSubdirectory("ng-advice-");
        try
        {
            var store=new ExperimentStore(Path.Combine(directory.FullName,"experiments"));
            var journal=new DiagnosticJournal(Path.Combine(directory.FullName,"journal"));
            var at=DateTimeOffset.UtcNow.AddMinutes(-12);
            var setup=new TrialSettings(144,ProxyCondition.Disabled,new(2560,1440),LinkCategory.Wired,BackgroundLoad.Quiet);
            var a=new ExperimentLabels(Endpoint.Laptop,Endpoint.Desktop,ScreenCount.Dual,30,RemoteCategory.Uu,
                LinkCategory.Wireless,Workload.GameAndVideo,Experience.Stutter) { Settings=setup };
            var b=variable switch
            {
                "TargetFps" => a with { Settings=setup with { TargetFps=90 } },
                "Resolution" => a with { Settings=setup with { Resolution=new(1920,1080) } },
                "Screens" => a with { Screens=ScreenCount.Single },
                _ => a with { BitrateMbps=14 }
            };
            b=b with { Feeling=Experience.Smooth };
            ExperimentSummary Add(int slot,ExperimentLabels labels)
            {
                var window=ExperimentSummary.From(ExperimentViewFixture.Rows(at.AddMinutes(slot)),labels);
                store.Save(window);
                return window;
            }
            JsonElement Compare(ExperimentSummary first,ExperimentSummary second,bool english=false)
            {
                var request=new { first=first.Id.ToString("N"),second=second.Id.ToString("N") };
                var reply=ExperimentQueries.Read(new("compare_experiments",JsonSerializer.SerializeToElement(request),true),
                    journal,store,default,english:english);
                Assert.False(reply.IsError);
                var json=JsonSerializer.SerializeToElement(reply.Data);
                Assert.Equal(PeerInsights.Comparison(first,second,store.Read(),english),json.GetProperty("report").GetString());
                return json;
            }
            var first=Add(0,a);
            var second=Add(1,b);
            var once=Compare(first,second);
            Assert.Equal("TooFew",once.GetProperty("recommendation").GetProperty("decision").GetString());
            Assert.Equal(JsonValueKind.Null,once.GetProperty("next").GetProperty("preferred").ValueKind);
            Assert.Equal(JsonValueKind.Null,once.GetProperty("next").GetProperty("BitrateMbps").ValueKind);
            Assert.DoesNotContain(target,once.GetProperty("next").GetProperty("text").GetString());
            Add(2,a);
            Add(3,b);
            var twice=Compare(first,second);
            var advice=twice.GetProperty("recommendation");
            Assert.Equal("KeepCurrent",advice.GetProperty("decision").GetString());
            Assert.Equal(2,advice.GetProperty("Pairs").GetInt32());
            Assert.Equal(variable,advice.GetProperty("Variable").GetString());
            var next=twice.GetProperty("next");
            Assert.Equal("second",next.GetProperty("preferred").GetString());
            Assert.Contains(target,next.GetProperty("text").GetString());
            Assert.Contains(original,next.GetProperty("text").GetString());
            if (variable=="BitrateMbps") Assert.Equal(14,next.GetProperty("BitrateMbps").GetInt32());
            else Assert.Equal(JsonValueKind.Null,next.GetProperty("BitrateMbps").ValueKind);
            var back=Compare(second,first,true);
            Assert.Equal("first",back.GetProperty("next").GetProperty("preferred").GetString());
            Assert.Contains("Try the baseline",back.GetProperty("next").GetProperty("text").GetString());
            var counter=Add(4,a with { Feeling=Experience.Smooth });
            Assert.Equal("Conflicting",Compare(first,second).GetProperty("recommendation").GetProperty("decision").GetString());
            store.Delete(counter.Id);
            Assert.Equal("KeepCurrent",Compare(first,second).GetProperty("recommendation").GetProperty("decision").GetString());
        }
        finally { directory.Delete(true); }
    }
}
