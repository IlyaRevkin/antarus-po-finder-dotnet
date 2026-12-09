# Лаунчер чата по фаиндеру. Открывает сессию Claude (оркестратор) прямо в папке проекта,
# где уже лежат CLAUDE.md, docs/finder-chat-context.md и память — контекст подхватывается сам.
#
# Логика ролей: по умолчанию поднимается Claude (оркестратор). Если у Claude кончились лимиты,
# запускай с -Codex — тогда откроется Codex-исполнитель в той же папке с тем же брифом.
#
# Перед стартом подтягиваем свежий код: дома и на рабочем ПК репозиторий общий, и чат должен
# открываться на последнем состоянии, а не на вчерашнем.

param([switch]$Codex)

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

Write-Host "== Чат по фаиндеру ==" -ForegroundColor Cyan
Write-Host "Папка: $repo"

# Свежий код (best-effort: нет сети — не беда, откроемся на локальном).
Write-Host "Подтягиваю свежий код..." -ForegroundColor DarkGray
try { git pull --quiet 2>$null } catch { Write-Host "git pull не прошёл — открываю на локальном состоянии." -ForegroundColor Yellow }

$brief = Join-Path $repo 'docs\finder-chat-context.md'
if (Test-Path $brief) {
    Write-Host "Контекст: docs/finder-chat-context.md (роль, документация, правила)" -ForegroundColor DarkGray
}

if ($Codex) {
    Write-Host "Режим: Codex-исполнитель (Claude вне лимитов)." -ForegroundColor Yellow
    codex
} else {
    Write-Host "Режим: Claude-оркестратор. Нет лимитов — работает он; кончились — перезапусти с -Codex." -ForegroundColor Green
    claude
}
