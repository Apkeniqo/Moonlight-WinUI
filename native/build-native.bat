@echo off
rem Builds mlrender.dll from every native source in this folder.
rem Dependencies (FFmpeg/opus headers+libs, MLC sources, OpenSSL) all come from
rem native\third_party + native\openssl via env.bat - no external repo needed.
rem PyroWave (experimental intra codec) uses an external build tree:
rem   native\build-pyrowave.bat  ->  ..\deps\pyrowave\build-msvc
rem Override the location with PYROWAVE_ROOT.
setlocal
call "%~dp0env.bat"
if errorlevel 1 exit /b 1
cd /d "%~dp0"

if not defined PYROWAVE_ROOT set "PYROWAVE_ROOT=%~dp0..\deps\pyrowave"
set "PYRO=%PYROWAVE_ROOT%"
if not exist "%PYRO%\pyrowave.h" (
    echo [native] ERROR: PyroWave source tree not found: %PYRO%
    echo [native]        Build it first: native\build-pyrowave.bat
    exit /b 1
)

cl /nologo /LD /MD /utf-8 /EHsc /std:c++17 /W3 /O2 ^
   /I"%LIBS%\include\x64" ^
   /I"%LIBS%\include" ^
   /I"%MLC%\src" ^
   /I"%OPENSSL%\include" ^
   /I"%PYRO%" ^
   /I"%PYRO%\third_party\Granite" ^
   /I"%PYRO%\third_party\Granite\third_party\khronos\vulkan-headers\include" ^
   mlrender.cpp mlsession.cpp mlaudio.cpp hud.cpp streamwin.cpp panel.cpp ^
   "%OPENSSL%\include\openssl\applink.c" ^
   /Fe:mlrender.dll /link ^
   /LIBPATH:"%LIBS%\lib\x64" ^
   /LIBPATH:"%~dp0mlc-build" ^
   /LIBPATH:"%~dp0mlc-build\enet" ^
   /LIBPATH:"%OPENSSL%\lib" ^
   /LIBPATH:"%PYRO%\build-msvc\Release" ^
   /LIBPATH:"%PYRO%\build-msvc\Granite\vulkan\Release" ^
   /LIBPATH:"%PYRO%\build-msvc\Granite\math\Release" ^
   /LIBPATH:"%PYRO%\build-msvc\Granite\util\Release" ^
   /LIBPATH:"%PYRO%\build-msvc\Granite\third_party\Release" ^
   avcodec.lib avformat.lib avutil.lib swscale.lib ^
   moonlight-common-c.lib enet.lib libssl.lib libcrypto.lib ^
   pyrowave-c-api-static.lib pyrowave.lib granite-vulkan.lib granite-math.lib granite-util.lib granite-volk.lib ^
   opus.lib ole32.lib ^
   ws2_32.lib winmm.lib crypt32.lib bcrypt.lib ^
   /MACHINE:X64 /DEBUG:NONE /INCREMENTAL:NO /PDB:NONE

rem pairtls.dll（配对 HTTPS 收尾用的 OpenSSL 客户端）单独编译，输出到本目录，
rem 再由 csproj 复制到输出目录。CI 不跑这一步就会缺 pairtls.dll、配对直接失败。
if exist "%~dp0build-pairtls.bat" call "%~dp0build-pairtls.bat"
exit /b %ERRORLEVEL%
