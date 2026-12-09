# Лаунчер чата по фаиндеру. Открывает сессию прямо в папке проекта, где уже лежат CLAUDE.md,
# docs/finder-chat-context.md и память — контекст подхватывается сам.
#
# Роли: по умолчанию поднимается Claude (оркестратор). Нет Claude на этой машине или кончились
# лимиты — поднимается Codex (исполнитель). Принудительно: -Claude или -Codex.
#
# Важно: ищем инструмент не только в PATH, но и в обычных местах установки — у ярлыка PATH бывает
# куцый, и голый `claude`/`codex` не находится, хотя сам инструмент стоит.

param([switch]$Codex, [switch]$Claude)

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

function Resolve-Tool([string]$name) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $probes = @(
        (Join-Path $HOME ".local\bin\$name.exe"),
        (Join-Path $HOME ".local\bin\$name.cmd"),
        (Join-Path $HOME ".local\bin\$name"),
        (Join-Path $HOME "AppData\Roaming\npm\$name.cmd"),
        (Join-Path $HOME "AppData\Roaming\npm\$name"),
        (Join-Path $HOME "AppData\Local\Programs\$name\$name.exe")
    )
    foreach ($p in $probes) { if (Test-Path $p) { return $p } }
    return $null
}

Write-Host "== Чат по фаиндеру ==" -ForegroundColor Cyan
Write-Host "Папка: $repo"

Write-Host "Подтягиваю свежий код..." -ForegroundColor DarkGray
$git = (Get-Command git -ErrorAction SilentlyContinue).Source
if (-not $git) { foreach ($p in @('C:\Program Files\Git\cmd\git.exe','C:\Program Files\Git\bin\git.exe')) { if (Test-Path $p) { $git = $p; break } } }
if ($git) { try { & $git pull --quiet 2>$null } catch { Write-Host "git pull не прошёл — открою на локальном состоянии." -ForegroundColor Yellow } }
else { Write-Host "git не найден — открою на локальном состоянии." -ForegroundColor Yellow }

if (Test-Path (Join-Path $repo 'docs\finder-chat-context.md')) {
    Write-Host "Контекст: docs/finder-chat-context.md" -ForegroundColor DarkGray
}

$claudePath = Resolve-Tool 'claude'
$codexPath  = Resolve-Tool 'codex'

# Какой инструмент поднимать.
$useCodex = $false
if ($Codex)       { $useCodex = $true }
elseif ($Claude)  { $useCodex = $false }
elseif (-not $claudePath -and $codexPath) { $useCodex = $true }  # Claude нет — исполнитель

if ($useCodex) {
    if (-not $codexPath) {
        Write-Host "Codex на этой машине не найден. Установи его или запусти ярлык с -Claude." -ForegroundColor Red
        Write-Host "Нажми любую клавишу, чтобы закрыть." ; [void][System.Console]::ReadKey($true) ; return
    }
    Write-Host "Режим: Codex-исполнитель ($codexPath)" -ForegroundColor Yellow
    & $codexPath
} else {
    if (-not $claudePath) {
        Write-Host "Claude на этой машине не найден." -ForegroundColor Red
        if ($codexPath) { Write-Host "Запускаю Codex-исполнителя вместо него ($codexPath)." -ForegroundColor Yellow ; & $codexPath ; return }
        Write-Host "И Codex тоже не найден. Поставь claude или codex. Нажми любую клавишу." ; [void][System.Console]::ReadKey($true) ; return
    }
    Write-Host "Режим: Claude-оркестратор ($claudePath). Кончились лимиты — перезапусти с -Codex." -ForegroundColor Green
    & $claudePath
}
