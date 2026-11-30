# GibCord 6.8 — buduje rnnoise.dll: RNNoise 0.2 (xiph, licencja BSD-3-Clause) z przypiętego commitu, model „little”, x64.
# Uruchamia CI (windows-latest, clang z LLVM) przed testami i publikacją; katalog native/out/win-x64 trzyma pamięć podręczna CI.
# Wynik: native/out/win-x64/rnnoise.dll (~1,7 MB) i rnnoise-COPYING.txt (licencja — jedzie razem z aplikacją).
# Lokalnie na Linuksie (testy rdzenia): native/rnnoise/buduj-rnnoise.sh (te same wersje).
# -DDISABLE_DEBUG_FLOAT jest obowiązkowe: bez niego w bibliotece lądują wagi float (DLL ~15 MB) i RNNoise liczy ~5× wolniej.
param([switch]$Force)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Invoke-WebRequest bez paska postępu jest wielokrotnie szybszy

$Commit = '70f1d256acd4b34a572f999a05c87bf00b67730d'                          # xiph/rnnoise, 22.02.2025 (po wydaniu 0.2)
$ModelSha = '0a8755f8e2d834eff6a54714ecc7d75f9932e845df35f8b59bc52a7cfe6e8b37'  # SHA-256 paczki z modelami (= model_version w tym commicie)

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$native = Split-Path -Parent $here
$src = Join-Path $native 'rnnoise-src'
$out = Join-Path $native 'out\win-x64'
$dll = Join-Path $out 'rnnoise.dll'
if ((Test-Path $dll) -and (Test-Path (Join-Path $out 'rnnoise-COPYING.txt')) -and -not $Force) {
  Write-Host ("rnnoise.dll już jest ({0:N0} KB, z pamięci podręcznej)" -f ((Get-Item $dll).Length / 1KB)); exit 0
}

function Run([string]$exe, [string[]]$a) {
  & $exe @a
  if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($exe)) zakończył się kodem $LASTEXITCODE ($($a[-1]))" }
}

# clang z LLVM (jest na obrazach windows-latest); gdyby nie było go w PATH — domyślne miejsce instalacji
$clang = (Get-Command clang -ErrorAction SilentlyContinue).Source
if (-not $clang) { $clang = 'C:\Program Files\LLVM\bin\clang.exe' }
if (-not (Test-Path $clang)) { throw 'Brak clang (LLVM) — bez niego nie zbuduję rnnoise.dll' }
$llvm = Split-Path -Parent $clang
Write-Host (& $clang --version | Select-Object -First 1)

# źródła: dokładnie ten commit (bez historii)
if (-not (Test-Path (Join-Path $src '.git'))) {
  New-Item -ItemType Directory -Force $src | Out-Null
  Run git @('-C', $src, 'init', '-q')
  Run git @('-C', $src, 'remote', 'add', 'origin', 'https://github.com/xiph/rnnoise.git')
}
Run git @('-C', $src, 'fetch', '-q', '--depth', '1', 'origin', $Commit)
Run git @('-C', $src, 'checkout', '-q', '--force', 'FETCH_HEAD')
if ((git -C $src rev-parse HEAD).Trim() -ne $Commit) { throw 'RNNoise: inny commit niż przypięty' }
$mv = (Get-Content (Join-Path $src 'model_version') -Raw).Trim()
if ($mv -ne $ModelSha) { throw "RNNoise: model_version ($mv) inny niż przypięty ($ModelSha)" }

# model: paczka z xiph.org, sprawdzona sumą SHA-256, zanim cokolwiek z niej rozpakujemy
$tgzName = "rnnoise_data-$ModelSha.tar.gz"
$tgz = Join-Path $native $tgzName
if (-not (Test-Path $tgz) -or (Get-FileHash $tgz -Algorithm SHA256).Hash.ToLower() -ne $ModelSha) {
  for ($i = 1; ; $i++) {
    try { Invoke-WebRequest "https://media.xiph.org/rnnoise/models/$tgzName" -OutFile $tgz -UseBasicParsing -TimeoutSec 300; break }
    catch { if ($i -ge 3) { throw }; Write-Host "Pobieranie modelu nie wyszło ($($_.Exception.Message)) — ponawiam"; Start-Sleep -Seconds (5 * $i) }
  }
}
$sha = (Get-FileHash $tgz -Algorithm SHA256).Hash.ToLower()
if ($sha -ne $ModelSha) { Remove-Item $tgz -Force; throw "RNNoise: zła suma SHA-256 modelu ($sha)" }
# tar z Windows (bsdtar), ścieżki względne — tar z Gita wziąłby „C:” za nazwę komputera
Push-Location $native
try { Run "$env:SystemRoot\System32\tar.exe" @('-xzf', $tgzName, '-C', 'rnnoise-src', 'src/rnnoise_data.h', 'src/rnnoise_data_little.c') }
finally { Pop-Location }

# kompilacja: jak ./configure --enable-x86-rtcd (SSE4.1 i AVX2 wybierane przy starcie), statyczne CRT (bez dodatkowych bibliotek Microsoftu),
# WIN32 + RNNOISE_BUILD + DLL_EXPORT = funkcje rnnoise_* eksportowane z DLL (clang sam nie definiuje WIN32 — bez tego DLL nie ma eksportów)
New-Item -ItemType Directory -Force $out | Out-Null
$obj = Join-Path $native 'obj-win-x64'
Remove-Item $obj -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $obj | Out-Null
$s = Join-Path $src 'src'
$cf = @('--target=x86_64-pc-windows-msvc', '-O2', '-fms-runtime-lib=static', '-w',
  '-DWIN32', '-DRNNOISE_BUILD', '-DDLL_EXPORT', '-DDISABLE_DEBUG_FLOAT=1', '-DRNN_ENABLE_X86_RTCD', '-DCPU_INFO_BY_C', '-D_CRT_SECURE_NO_WARNINGS',
  "-I$src\include", "-I$s")
$files = @(
  @('denoise', @()), @('rnn', @()), @('pitch', @()), @('kiss_fft', @()), @('celt_lpc', @()), @('nnet', @()), @('nnet_default', @()),
  @('parse_lpcnet_weights', @()), @('rnnoise_tables', @()), @('rnnoise_data_little', @()),
  @('x86\x86cpu', @()), @('x86\x86_dnn_map', @()), @('x86\nnet_sse4_1', @('-msse4.1')), @('x86\nnet_avx2', @('-mavx', '-mfma', '-mavx2')))
$objs = @()
foreach ($f in $files) {
  $o = Join-Path $obj ((Split-Path -Leaf $f[0]) + '.o')
  Run $clang ($cf + $f[1] + @('-c', (Join-Path $s ($f[0] + '.c')), '-o', $o))
  $objs += $o
}
Run $clang (@('--target=x86_64-pc-windows-msvc', '-shared', '-fuse-ld=lld', '-fms-runtime-lib=static', '-o', $dll) + $objs)
Remove-Item (Join-Path $out '*.lib'), (Join-Path $out '*.exp'), (Join-Path $out '*.pdb') -ErrorAction SilentlyContinue
Remove-Item $obj -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $src 'COPYING') (Join-Path $out 'rnnoise-COPYING.txt') -Force

# sprawdzenie: eksporty, zależności, rozmiar (z wagami float byłoby ~15 MB — znak, że zabrakło DISABLE_DEBUG_FLOAT)
$readobj = Join-Path $llvm 'llvm-readobj.exe'
$size = (Get-Item $dll).Length
Write-Host ("rnnoise.dll: {0:N0} KB (RNNoise {1}, model little)" -f ($size / 1KB), $Commit.Substring(0, 7))
if (Test-Path $readobj) {
  $exp = (& $readobj --coff-exports $dll | Select-String 'Name: (rnnoise_\w+)' | ForEach-Object { $_.Matches[0].Groups[1].Value })
  Write-Host "eksporty: $($exp -join ', ')"
  foreach ($need in 'rnnoise_create', 'rnnoise_destroy', 'rnnoise_process_frame', 'rnnoise_get_frame_size') {
    if ($exp -notcontains $need) { Remove-Item $dll -Force; throw "rnnoise.dll nie eksportuje $need" }
  }
  $imp = (& $readobj --coff-imports $dll | Select-String 'Name: (\S+\.dll)' | ForEach-Object { $_.Matches[0].Groups[1].Value } | Sort-Object -Unique)
  Write-Host "zależy od: $($imp -join ', ')"
}
if ($size -gt 6MB) { Remove-Item $dll -Force; throw 'rnnoise.dll za duża — czy na pewno z -DDISABLE_DEBUG_FLOAT?' }
