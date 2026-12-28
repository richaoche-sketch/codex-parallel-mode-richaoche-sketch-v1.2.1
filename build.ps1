param([switch]$Test,[switch]$Preview,[switch]$Memory)
$ErrorActionPreference='Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
$framework="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc=Join-Path $framework csc.exe
$options=@('/nologo','/optimize+','/codepage:65001','/platform:x64',"/lib:$framework\WPF",'/r:PresentationCore.dll,PresentationFramework.dll,WindowsBase.dll,System.Xaml.dll,UIAutomationClient.dll,UIAutomationTypes.dll,System.Web.Extensions.dll,System.Drawing.dll,System.Windows.Forms.dll')
$options+='/r:Accessibility.dll'
$null=New-Item -Path "$PSScriptRoot\out" -ItemType Directory -Force
if(!(Test-Path -LiteralPath '.\out\WindowsAccessibility.dll') -or
    (Get-Item '.\out\WindowsAccessibility.dll').LastWriteTime -lt (Get-Item '.\tests\ImportAccessibility.cs').LastWriteTime){
    Push-Location -LiteralPath "$PSScriptRoot\out"
    try{
        & $csc /nologo /codepage:65001 /target:exe /platform:x64 /out:ImportAccessibility.exe ..\tests\ImportAccessibility.cs
        if($LASTEXITCODE){throw 'Windows metadata importer compilation failed'}
        & .\ImportAccessibility.exe
        if($LASTEXITCODE){throw 'Windows metadata import failed'}
    }finally{Pop-Location}
}
$options+='/link:out\WindowsAccessibility.dll'
$package=Join-Path $PSScriptRoot 'plugins\parallel-mode'
$files=@(Get-ChildItem -LiteralPath "$PSScriptRoot\src" -Filter '*.cs' | Select-Object -ExpandProperty FullName)
if($Test -or $Memory){
   $testpath=New-Item -ItemType Directory -Force -Path "$PSScriptRoot\out"
   Copy-Item -LiteralPath "$package\mode.py" -Destination $testpath.FullName
   & $csc @options /target:exe /main:ParallelMode.PanelTests /out:out\PanelTests.exe @files tests\PanelTests.cs
   if($LASTEXITCODE){throw 'Panel test compilation failed'}
   if($Preview){ & .\out\PanelTests.exe $testpath.FullName }else{ & .\out\PanelTests.exe }
   if($LASTEXITCODE){throw 'Panel tests failed'}
   & $csc @options /target:exe /main:ParallelMode.HostTests /out:out\HostTests.exe @files tests\HostTests.cs
   if($LASTEXITCODE){throw 'Host test compilation failed'}
   if($Preview){ & .\out\HostTests.exe $testpath.FullName }else{ & .\out\HostTests.exe }
   if($LASTEXITCODE){throw 'Host tests failed'}
   & $csc @options /target:exe /main:ParallelMode.StabilityTests /out:out\StabilityTests.exe @files tests\StabilityTests.cs
   if($LASTEXITCODE){throw 'Stability test compilation failed'}
   & .\out\StabilityTests.exe
   if($LASTEXITCODE){throw 'Stability tests failed'}
   if(Test-Path -LiteralPath tests\AnchorTests.cs){
      & $csc @options /target:exe /main:ParallelMode.AnchorTests /out:out\AnchorTests.exe @files tests\AnchorTests.cs
      if($LASTEXITCODE){throw 'Anchor test compilation failed'}
      & .\out\AnchorTests.exe
      if($LASTEXITCODE){throw 'Anchor tests failed'}
   }
   & $csc @options /target:exe /main:ParallelMode.AccessibleButtonsTests /out:out\AccessibleButtonsTests.exe @files tests\AccessibleButtonsTests.cs
   if($LASTEXITCODE){throw 'Accessibility fallback test compilation failed'}
   & .\out\AccessibleButtonsTests.exe
   if($LASTEXITCODE){throw 'Accessibility fallback tests failed'}
   if($Memory){
      & $csc @options /target:exe /main:ParallelMode.ScanMemoryTests /out:out\ScanMemoryTests.exe @files tests\ScanMemoryTests.cs
      if($LASTEXITCODE){throw 'Scan memory test compilation failed'}
      & .\out\ScanMemoryTests.exe
      if($LASTEXITCODE){throw 'Scan memory test failed'}
   }
}else{
   & $csc @options /target:winexe /main:ParallelMode.Program "/out:$package\ParallelMode.exe" @files
   if($LASTEXITCODE){throw 'Compilation failed'}
}
} finally { Pop-Location }
