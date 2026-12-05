# 打包 PyroWave 构建依赖（头文件 + 预编译静态库），供 GitHub Actions 复用。
# 用法：powershell -ExecutionPolicy Bypass -File tools/bundle-pyrowave-deps.ps1
# 产物：dist/pyrowave-deps.zip（上传到 GitHub Release，CI 里下载解压到 _pyrowave，本地放在 deps/pyrowave）
param(
    [string]$PyroWaveRoot = '',
    [string]$Output = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $root 'dist\pyrowave-deps.zip'
}
if ([string]::IsNullOrWhiteSpace($PyroWaveRoot)) {
    $PyroWaveRoot = Join-Path $root 'deps\pyrowave'
}

if (-not (Test-Path (Join-Path $PyroWaveRoot 'pyrowave.h'))) {
    throw "PyroWave source tree not found: $PyroWaveRoot"
}

$stage = Join-Path $env:TEMP ('pyrowave-deps-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null

function Copy-Headers([string]$src, [string]$dst) {
    if (-not (Test-Path $src)) { return }
    New-Item -ItemType Directory -Path $dst -Force | Out-Null
    Get-ChildItem $src -File -Recurse -Include *.h, *.hpp |
        Where-Object { $_.FullName -notmatch '\\build-msvc\\' } |
        ForEach-Object {
            $rel = $_.FullName.Substring($src.Length).TrimStart('\', '/')
            $target = Join-Path $dst $rel
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item $_.FullName $target -Force
        }
}

# 1) PyroWave 顶层头文件（-Include 单独用不生效，必须配 -Path 通配）
foreach ($pattern in @('*.h', '*.hpp')) {
    Get-ChildItem -Path (Join-Path $PyroWaveRoot $pattern) -File -ErrorAction SilentlyContinue |
        ForEach-Object { Copy-Item $_.FullName (Join-Path $stage $_.Name) -Force }
}

# 2) Granite 头文件（编译 mlrender/mlsession 需要的 include 路径）
$granite = Join-Path $PyroWaveRoot 'third_party\Granite'
if (Test-Path $granite) {
    foreach ($dir in @('vulkan', 'util', 'math', 'base', 'third_party\volk',
                       'third_party\khronos\vulkan-headers\include')) {
        Copy-Headers (Join-Path $granite $dir) (Join-Path $stage "third_party\Granite\$dir")
    }
}

# 3) 预编译静态库
$libMap = @{
    'build-msvc\Release'                            = 'build-msvc\Release'
    'build-msvc\Granite\vulkan\Release'             = 'build-msvc\Granite\vulkan\Release'
    'build-msvc\Granite\math\Release'               = 'build-msvc\Granite\math\Release'
    'build-msvc\Granite\util\Release'               = 'build-msvc\Granite\util\Release'
    'build-msvc\Granite\third_party\Release'        = 'build-msvc\Granite\third_party\Release'
}

foreach ($pair in $libMap.GetEnumerator()) {
    $src = Join-Path $PyroWaveRoot $pair.Key
    $dst = Join-Path $stage $pair.Value
    if (-not (Test-Path $src)) { continue }
    New-Item -ItemType Directory -Path $dst -Force | Out-Null
    Get-ChildItem -Path (Join-Path $src '*.lib') -File | ForEach-Object { Copy-Item $_.FullName $dst -Force }
}

# 4) 压缩
New-Item -ItemType Directory -Path (Split-Path -Parent $Output) -Force | Out-Null
if (Test-Path $Output) { Remove-Item $Output -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $Output, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue

$size = [math]::Round((Get-Item $Output).Length / 1MB, 1)
Write-Output "OK: $Output ($size MB)"
