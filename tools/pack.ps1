# Builds the program folder and the zip file that people download.
param([string]$Output = 'artifacts')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$folder = "$Output/FastFiles"
foreach ($project in 'FastFiles.App', 'FastFiles.Shell') {
    dotnet publish "$root/src/$project" -c Release -r win-x64 -o $folder
    if ($LASTEXITCODE -ne 0) { throw "The build of $project failed." }
}
Remove-Item "$folder/*.pdb"
Copy-Item "$root/tools/使用說明.txt" $folder
Copy-Item "$root/licenses" "$folder/licenses" -Recurse -Force
Copy-Item "$root/LICENSE" "$folder/LICENSE.txt" -Force
$version = ([xml](Get-Content "$root/Directory.Build.props")).Project.PropertyGroup.Version
$zip = "$Output/FastFiles-$version-win-x64.zip"
Compress-Archive $folder $zip -Force
"$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())  FastFiles-$version-win-x64.zip" | Set-Content "$zip.sha256"
Get-ChildItem $folder -File | Format-Table Name, Length
Get-Item $zip | Format-Table Name, Length
