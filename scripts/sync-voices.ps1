#requires -Version 5.1
<#
.SYNOPSIS
    Скачивает и обновляет голоса Piper из официального репозитория rhasspy/piper-voices.

.DESCRIPTION
    Проходит по указанным языкам, находит в Hugging Face файлы моделей
    `*.onnx` и их конфигурации `*.onnx.json`, кладёт их в `models/tts-models`
    (плоско, как ожидает TtsVoiceCatalog) и обновляет файлы, если размер
    изменился или включён ключ -Force. Уже актуальные файлы пропускаются.
    После скачивания новые голоса сразу видны в /talk без перезапуска.

.PARAMETER Language
    Коды языков Piper в формате `ru_RU`, `en_US` и т.п. По умолчанию `ru_RU`.

.PARAMETER ModelsPath
    Каталог для моделей. По умолчанию `models/tts-models` в корне репозитория.

.PARAMETER Force
    Перекачать все файлы выбранных языков, даже если размеры совпадают.

.EXAMPLE
    scripts\sync-voices.ps1
    Докачает новые русские голоса и обновит изменившиеся модели.

.EXAMPLE
    scripts\sync-voices.ps1 -Language ru_RU,en_US
    Добавит и русские, и английские голоса.
#>
[CmdletBinding()]
param(
    [string[]]$Language = @('ru_RU'),

    [string]$ModelsPath,

    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

try {
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
}
catch {
    # Кодировка консоли непринципиальна — продолжаем.
}

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ModelsPath)) {
    $ModelsPath = Join-Path $repoRoot 'models\tts-models'
}
elseif (-not [System.IO.Path]::IsPathRooted($ModelsPath)) {
    $ModelsPath = Join-Path $repoRoot $ModelsPath
}

New-Item -ItemType Directory -Force -Path $ModelsPath | Out-Null

$repo = 'rhasspy/piper-voices'
$revision = 'main'
$downloaded = 0
$updated = 0
$skipped = 0
$failed = 0

foreach ($lang in $Language) {
    if ($lang -notmatch '^(?<prefix>[a-z]{2})_(?<locale>[A-Z]{2})$') {
        Write-Warning "Пропускаю «$lang»: ожидается код вида ru_RU."
        continue
    }

    $prefix = "$($Matches['prefix'])/$lang"
    $apiUrl = "https://huggingface.co/api/models/$repo/tree/$revision/$prefix`?recursive=true"
    Write-Host "Проверяю голоса $lang в $repo..."

    try {
        $entries = Invoke-RestMethod -Uri $apiUrl -Headers @{ Accept = 'application/json' }
    }
    catch {
        $failed++
        Write-Warning "Не удалось получить список моделей $lang`: $($_.Exception.Message)"
        continue
    }

    $files = @($entries | Where-Object {
        $_.type -eq 'file' -and $_.path -match '\.onnx(\.json)?$'
    })

    foreach ($entry in $files) {
        $name = Split-Path -Leaf $entry.path
        if ($name -notmatch '^[A-Za-z]{2}_[A-Za-z]{2}-[a-z0-9][a-z0-9_-]*-(x_low|low|medium|high)\.onnx(\.json)?$') {
            continue
        }

        $target = Join-Path $ModelsPath $name
        $exists = Test-Path -LiteralPath $target
        $remoteSize = [int64]$entry.size
        if ($exists -and -not $Force) {
            $localSize = (Get-Item -LiteralPath $target).Length
            if ($localSize -eq $remoteSize) {
                $skipped++
                continue
            }
        }

        $url = "https://huggingface.co/$repo/resolve/$revision/$($entry.path)"
        $temp = "$target.download"
        try {
            & curl.exe -fsSL --retry 3 -o $temp $url
            if ($LASTEXITCODE -ne 0) {
                throw "curl завершился с кодом $LASTEXITCODE"
            }

            Move-Item -Force -LiteralPath $temp -Destination $target
            if ($exists) {
                $updated++
                Write-Host "  обновлён: $name"
            }
            else {
                $downloaded++
                Write-Host "  скачан:   $name"
            }
        }
        catch {
            $failed++
            Remove-Item -Force -LiteralPath $temp -ErrorAction SilentlyContinue
            Write-Warning "Не удалось скачать $name`: $($_.Exception.Message)"
        }
    }
}

Write-Host "Готово: новых $downloaded, обновлено $updated, пропущено $skipped, ошибок $failed."
if ($failed -gt 0) {
    exit 1
}
