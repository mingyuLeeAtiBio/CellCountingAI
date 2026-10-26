# ml 폴더에 가상환경을 만들고 PyTorch(CUDA 12.8) + 의존성을 설치한다.
# 실행: PowerShell 에서  .\setup_env.ps1   (Python 3.11 또는 3.12 가 PATH 에 있어야 함)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$py = $null
# PATH 갱신 전이어도 찾을 수 있도록 python.org 기본 설치 경로를 먼저 본다
$direct = @("$env:LOCALAPPDATA\Programs\Python\Python312\python.exe", "$env:LOCALAPPDATA\Programs\Python\Python311\python.exe",
            "C:\Python312\python.exe", "C:\Python311\python.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($direct) { $py = "`"$direct`"" }
foreach ($cand in @("py -3.12", "py -3.11", "python3.12", "python3.11", "python")) {
    if ($py) { break }
    try {
        $v = & cmd /c "$cand -c `"import sys;print(sys.version_info[:2])`"" 2>$null
        if ($LASTEXITCODE -eq 0 -and $v -match "\((3), (1[12])\)") { $py = $cand; break }
    } catch {}
}
if (-not $py) {
    Write-Host "Python 3.11/3.12 를 찾지 못했습니다. https://www.python.org/downloads/windows/ 에서 설치 후 다시 실행하세요." -ForegroundColor Red
    Write-Host "(Microsoft Store 의 python 스텁은 사용할 수 없습니다.)"
    exit 1
}
Write-Host "Python: $py"

& cmd /c "$py -m venv .venv"
& .\.venv\Scripts\python.exe -m pip install --upgrade pip
# Blackwell(RTX 50xx) 포함 최신 GPU: CUDA 12.8 빌드
& .\.venv\Scripts\python.exe -m pip install torch torchvision --index-url https://download.pytorch.org/whl/cu128
& .\.venv\Scripts\python.exe -m pip install -r requirements.txt
& .\.venv\Scripts\python.exe check_env.py
Write-Host "`n완료. WPF 앱의 학습 탭은 ml\.venv\Scripts\python.exe 를 자동으로 사용합니다." -ForegroundColor Green
