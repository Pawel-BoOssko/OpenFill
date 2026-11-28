using System.Text.Json.Nodes;
using OpenFill.Core.Agent;
using OpenFill.Core.Browser;

public static class Z31EvidenceSmoke
{
    private const string Url = "https://chatgpt.com/c/abc123";
    private const string Payload = "Test 123";
    private static PageModel Page(string url = Url, string value = Payload, bool stop = false)
    {
        var buttons = new JsonArray(new JsonObject { ["id"]="send", ["text"]="Wy\u015Blij", ["disabled"]=false });
        if (stop) buttons.Add(new JsonObject { ["id"]="stop", ["text"]="Zatrzymaj" });
        return new PageModel { Url=url, Raw=new JsonObject { ["buttons"]=buttons,
            ["looseFields"]=new JsonArray(new JsonObject { ["id"]="composer", ["type"]="text", ["value"]=value }) } };
    }
    private static void Nav(Z31SendEvidence e)
    {
        e.Observe("navigate",new JsonObject{["url"]=Url},ToolResult.Text("Opened"),null,Page());
        Wait(e,10000);
    }
    private static void Wait(Z31SendEvidence e,int ms) => e.Observe("wait",new JsonObject{["ms"]=ms},ToolResult.Text($"Waited {ms} ms."),null,null);
    private static void Act(Z31SendEvidence e,string id,string action,string? value,PageModel page,bool ok = true)
        => e.Observe("act",new JsonObject{["id"]=id,["action"]=action,["value"]=value},new ToolResult(new JsonObject{["id"]=id,["ok"]=ok}.ToJsonString(),ok),page,page);
    private static Z31SendEvidence Build(bool sendOk=true,string payload=Payload,string url=Url,int finalWait=20000,bool stop=false,bool stopHandled=false,bool duplicate=false,bool postRead=false,int navigationWait=0)
    {
        var e=new Z31SendEvidence(Url,Payload);
        if(navigationWait == 0) Nav(e);
        else e.Observe("navigate",new JsonObject{["url"]=Url},ToolResult.Text($"Opened.\nLOCAL NAVIGATION WAIT MS: {navigationWait}\nLIVE PAGE:"),null,Page());
        var page=Page(url, "",stop);
        e.Observe("get_page",new JsonObject(),ToolResult.Text("page"),null,page);
        if(stopHandled){Act(e,"stop","click",null,page);Wait(e,15000);Wait(e,15000);page=Page(url,"");}
        Act(e,"composer","set",payload,page);
        Wait(e,10000);
        page=Page(url,payload);
        e.Observe("get_page",new JsonObject(),ToolResult.Text("page"),null,page);
        Act(e,"send","click",null,page,sendOk);
        if(duplicate)Act(e,"send","click",null,page);
        if(finalWait>=15000){Wait(e,15000);if(finalWait>15000)Wait(e,finalWait-15000);}else Wait(e,finalWait);
        if(postRead)e.Observe("get_page",new JsonObject(),ToolResult.Text("page"),page,page);
        return e;
    }
    public static IEnumerable<(string Name,bool Actual,bool Expected)> Cases()
    {
        var partial=new RunConclusion("partial","unverified delivery",null);
        yield return ("Z31 complete UI proof",Build().Complete,true);
        yield return ("Z31 native navigation wait proof",Build(navigationWait:10000).Complete,true);
        yield return ("Z31 short native navigation wait rejected",Build(navigationWait:9000).Complete,false);
        yield return ("Z31 partial model classification corrected",Build().Classify(partial).Status=="success",true);
        yield return ("Z31 failure not converted",Build().Classify(partial with{Status="failed"}).Status=="failed",true);
        yield return ("Z31 explicit terminal stop not converted",Build().Classify(partial with{FinishReason="timeout"}).Status=="partial",true);
        yield return ("Z31 failed click not proof",Build(sendOk:false).Complete,false);
        yield return ("Z31 wrong message not proof",Build(payload:"wrong").Complete,false);
        yield return ("Z31 wrong conversation not proof",Build(url:"https://chatgpt.com/c/wrong").Complete,false);
        yield return ("Z31 missing final wait not proof",Build(finalWait:15000).Complete,false);
        yield return ("Z31 visible stop ignored",Build(stop:true).Complete,false);
        yield return ("Z31 visible stop handled",Build(stop:true,stopHandled:true).Complete,true);
        yield return ("Z31 duplicate click not proof",Build(duplicate:true).Complete,false);
        yield return ("Z31 post-send read not proof",Build(postRead:true).Complete,false);
    }
}
