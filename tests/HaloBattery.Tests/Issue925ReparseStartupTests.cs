using System.Diagnostics;
using HaloBattery.Core.Updates;

namespace HaloBattery.Tests;

/// <summary>#925: a copy started through a junction (Scoop's apps\halobattery\current) or with its temp
/// staging folder behind one must still start without admin: the updater only refuses automatic installs.</summary>
public sealed class Issue925ReparseStartupTests : IDisposable
{
    private readonly string root=Path.Combine(Environment.GetEnvironmentVariable("HALOBATTERY_TEST_ROOT")??Path.GetTempPath(),"halo-925-"+Guid.NewGuid().ToString("N"));
    private readonly List<string> links=new();
    public Issue925ReparseStartupTests()=>Directory.CreateDirectory(root);
    public void Dispose()
    {
        foreach(string link in links)if(Directory.Exists(link))Directory.Delete(link,false); // the junction only, never its target
        if(Directory.Exists(root))Directory.Delete(root,true);
    }

    private string App(string name)
    {
        string app=Path.Combine(root,name);Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app,"HaloBattery.exe"),"fixture");return app;
    }
    private async Task<string> JunctionAsync(string link,string target)
    {
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"cmd.exe"))
        {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string argument in new[]{"/d","/c","mklink","/J",link,target})start.ArgumentList.Add(argument);
        using var command=Process.Start(start)!;
        string output=await command.StandardOutput.ReadToEndAsync(),error=await command.StandardError.ReadToEndAsync();
        await command.WaitForExitAsync();
        Assert.True(command.ExitCode==0,output+error);links.Add(link);
        Assert.True((File.GetAttributes(link)&FileAttributes.ReparsePoint)!=0);return link;
    }
    private UpdateRuntimeContext Context(string app,string? stage=null)=>
        new("2.1.1","stable",app,Path.Combine(app,"HaloBattery.exe"),Path.Combine(root,"profile"),stage??Path.Combine(root,"temp","HaloBattery-update"));
    private static WindowsUpdateInstaller Installer(UpdateRuntimeContext context)=>
        new(null,new FakeInstalledVersionRegistry(""),()=>context.ExecutablePath,new UpdateProcessSecurity(false,_=>true));

    [Fact]
    public void ThePlainFolderIsAllowedSoTheJunctionCasesBelowFailOnlyOnTheJunction()
    {
        var context=Context(App("plain"));
        var eligibility=Installer(context).GetEligibility(context);
        Assert.True(eligibility.Allowed,eligibility.Reason);
    }

    [Fact]
    public async Task AScoopStyleCurrentJunctionRefusesAutomaticInstallInsteadOfThrowing()
    {
        string target=App("1.0");string current=await JunctionAsync(Path.Combine(root,"current"),target);
        var context=Context(current);
        var eligibility=Installer(context).GetEligibility(context);
        Assert.False(eligibility.Allowed);Assert.Equal("Update path traverses a reparse point.",eligibility.Reason);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target,".halobattery-write-*")); // refused before the write probe
    }

    [Fact]
    public async Task AStagingFolderBehindAJunctionRefusesAutomaticInstallInsteadOfThrowing()
    {
        string real=Path.Combine(root,"real-temp");Directory.CreateDirectory(real);
        string temp=await JunctionAsync(Path.Combine(root,"temp"),real);
        var context=Context(App("plain"),Path.Combine(temp,"HaloBattery-update"));
        var eligibility=Installer(context).GetEligibility(context);
        Assert.False(eligibility.Allowed);Assert.Equal("Update path traverses a reparse point.",eligibility.Reason);
    }

    [Fact]
    public async Task TheUpdateServiceStillStartsFromAJunctionWithInstallsOff()
    {
        string current=await JunctionAsync(Path.Combine(root,"current"),App("1.0"));
        var context=Context(current);
        var callbacks=new UpdateServiceCallbacks{CommitAsync=(_,_)=>Task.FromResult(true),OpenRelease=_=>{},RequestExit=()=>{}};
        using var service=new ApplicationUpdateService(new UpdateProcessSecurity(false,_=>true),context,callbacks,new(false,false),null,Installer(context));
        Assert.False(service.Snapshot.InstallOk);Assert.Equal("Update path traverses a reparse point.",service.Snapshot.InstallReason);
    }

    [Fact]
    public async Task InstalledVersionSyncThroughAJunctionIsSkippedNotThrown()
    {
        string current=await JunctionAsync(Path.Combine(root,"current"),App("1.0"));
        var context=Context(current);var registry=new FakeInstalledVersionRegistry(current);
        Assert.False(InstalledUpdateVersion.TrySync(context,registry,context.ExecutablePath));
        Assert.Equal(0,registry.Opens);
    }
}
