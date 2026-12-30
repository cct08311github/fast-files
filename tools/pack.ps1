# Builds the program folder and the zip file that people download.
param([string]$Output = 'artifacts')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$folder = "$Output/FastFiles"
$version = ([xml](Get-Content "$root/Directory.Build.props")).Project.PropertyGroup.Version
if ($version -cnotmatch '\A(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){3}\z' -or @($version.Split('.') | Where-Object { [double]$_ -gt 65535 }).Count) {
    throw "The version '$version' is not A.B.C.D with parts up to 65535."
}
# Before the build: the release job accepts only these first lines. UTF-8, and a byte order mark stays part of the line.
$notes = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$root/tools/release-notes.md"))
$title = ($notes -split "`n")[0] -replace "`r\z"
if ($title -cnotmatch "\A## (尚未發佈|$([regex]::Escape($version))(\u3000.*)?)\z") {
    throw "The release notes are headed '$title', not version $version."
}
# Publishing keeps what an earlier build left, and that would go into the zip. Only the folder of this script is removed.
$full = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($folder))
if (Test-Path -LiteralPath $full) {
    if ($full -ne [IO.Path]::GetFullPath((Join-Path $root 'artifacts/FastFiles'))) {
        throw "$full exists. Remove it first; this script only removes artifacts/FastFiles of this repository."
    }
    Remove-Item -LiteralPath $full -Recurse -Force
}
foreach ($project in 'FastFiles.App', 'FastFiles.Shell') {
    dotnet publish "$root/src/$project" -c Release -r win-x64 -p:FastFilesMeasure=false -p:RestoreLockedMode=true -o $folder
    if ($LASTEXITCODE -ne 0) { throw "The build of $project failed." }
}
Remove-Item "$folder/*.pdb"
Copy-Item "$root/tools/使用說明.txt" $folder
Copy-Item "$root/licenses" "$folder/licenses" -Recurse -Force
Copy-Item "$root/LICENSE" "$folder/LICENSE.txt" -Force
$zip = "$Output/FastFiles-$version-win-x64.zip"
# Refuse stale measurement files too, if a previous build used the wrong directory.
if ((Get-ChildItem -LiteralPath $folder -Recurse -Force -Filter 'FastFiles.Measure*') -or
    !(Test-Path -LiteralPath "$folder/FastFiles.exe" -PathType Leaf)) {
    throw 'Expected the download build without measurement files.'
}
Compress-Archive $folder $zip -Force
# LF, UTF-8 without a byte order mark: the release job checks this file on Linux.
$hashFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath("$zip.sha256")
[IO.File]::WriteAllText($hashFile, "$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())  FastFiles-$version-win-x64.zip`n")
Set-Content "$Output/version.txt" $version -NoNewline
Copy-Item "$root/tools/release-notes.md" $Output -Force
Get-ChildItem $folder -File | Format-Table Name, Length
Get-Item $zip | Format-Table Name, Length
