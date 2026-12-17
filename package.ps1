# Builds the shareable package: programs + runtime assets only (no settings, logs, backups, build records or previews).
# Phase 2 gets its own package; the phase-1 folder and zip next to it are left untouched.
param([string]$OutDir = (Join-Path (Split-Path $PSScriptRoot) '分享包'), [string]$BinDir = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$name = 'date and ai'
$stage = Join-Path $OutDir $name
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null

foreach ($exe in 'AgentDesktopPet.exe', 'AgentPetHook.exe', 'AgentPetSetup.exe', 'AgentPetMcp.exe', 'AgentPetTaskHost.exe') {
    Copy-Item (Join-Path $BinDir $exe) $stage
}

# DeepSeek Harness plugin (the setup looks for integrations\dsh-plugin next to it)
$plug = Join-Path $stage 'integrations\dsh-plugin'
robocopy (Join-Path $PSScriptRoot 'integrations\dsh-plugin') $plug /E /XF *.test.mjs /NFL /NDL /NJH /NJS /NP | Out-Null

# Runtime assets: manifest + per-character frames. Skipped: gifs, previews, build records, notes.
foreach ($folder in '角色动作素材_v4', '角色动作素材_v5_第二阶段增补', '角色动作素材_v6_上下行走增补', '角色动作素材_v7_图标操作动作增补', '角色拖拽反馈_v2', '角色摇晕反馈_v1') {
    $src = Join-Path $root $folder; $dst = Join-Path $stage $folder
    robocopy $src $dst /E /XD '制作记录' '预览' 'effects' /XF *.gif *.md *.html *.mp4 *.webm *.cs spritesheet.png '导出检查.json' '完整关键帧.png' /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "copy failed: $folder" }
}

Copy-Item (Join-Path $PSScriptRoot '朋友用_使用说明.txt') (Join-Path $stage '使用说明.txt')

$zip = Join-Path $OutDir "$name.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $true, [Text.Encoding]::UTF8)
"package: $zip  ($([math]::Round((Get-Item $zip).Length / 1MB)) MB)"
