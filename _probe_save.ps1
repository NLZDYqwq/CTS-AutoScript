$d = "E:\dsh文件\CTS-Studio\_probe_boost"
if (Test-Path $d) { Remove-Item $d -Recurse -Force }
New-Item -ItemType Directory -Path $d -Force | Out-Null

@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <Nullable>disable</Nullable>
    <AssemblyName>boostprobe</AssemblyName>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
    <Compile Include="E:\dsh文件\CTS-Studio\CtsStudio\Core\Nrbf.cs" />
    <Compile Include="E:\dsh文件\CTS-Studio\CtsStudio\Core\SaveModel.cs" />
  </ItemGroup>
</Project>
'@ | Set-Content "$d\probe.csproj" -Encoding UTF8

@'
using System;
using System.Linq;
using CtsStudio.Core;

class P {
    static void Main(string[] a) {
        var info = SaveModel.Load(a[0]);
        Console.WriteLine("parseError=" + (info.parseError ?? "(null)"));
        Console.WriteLine("stateVars=" + info.items.Count(i => i.Group == "stateVars"));
        Console.WriteLine("--- stateVars 里含 ad/pass/noads/boost 的项 ---");
        foreach (var i in info.items.Where(x => x.Group == "stateVars")) {
            string k = (i.Id ?? "").ToLowerInvariant();
            if (k.Contains("ad") || k.Contains("pass") || k.Contains("noad") || k.Contains("boost") || k.Contains("nano"))
                Console.WriteLine($"  {i.Group}/{i.Id}  owned={i.Owned} exp={i.OwnedExponent}");
        }
    }
}
'@ | Set-Content "$d\Program.cs" -Encoding UTF8

Push-Location $d
& dotnet run --project "$d\probe.csproj" -c Release -- "C:\Users\NLZDY\AppData\LocalLow\Computer Lunch\Cell to Singularity\savedGames.gd" 2>&1 | Select-Object -Last 30
Pop-Location