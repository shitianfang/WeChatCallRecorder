@echo off
chcp 65001 >nul
setlocal

echo ========================================
echo  WeChatCallRecorder 一键编译与环境初始化
echo ========================================
echo.

echo [1/3] 编译 C# 托盘录音程序 (.NET 8)...
dotnet build "%~dp0WeChatCallRecorder.csproj" -c Release --nologo
if errorlevel 1 (
    echo [错误] 编译失败，请确认已安装 .NET 8 SDK。
    pause
    exit /b 1
)

echo.
echo [2/3] 安装本地离线转录依赖 (sherpa-onnx)...
python -m pip install -r "%~dp0requirements.txt"
if errorlevel 1 (
    echo [警告] Python 依赖安装失败。你仍可使用纯录音功能，或手动运行: pip install -r requirements.txt
) else (
    echo.
    echo [3/3] 下载离线 SenseVoice-Small + Silero VAD 模型...
    python "%~dp0transcriber.py" --setup
)

echo.
echo 初始化完成！双击 "启动微信通话录音.bat" 即可运行。
pause
