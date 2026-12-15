<p align="center">
  <img src="src/SciFile.App/Assets/Scifile.png" width="80" height="80" alt="SciFile">
</p>

<h1 align="center">SciFile</h1>

<p align="center">整理科研文件，记录实验条件，追溯数据来源。</p>

<p align="center">
  <a href="https://github.com/geng-152/SciFile/releases"><strong>↓ 下载 Windows 版</strong></a>
  &nbsp; · &nbsp;
  <a href="https://scifile.cn/">官方网站</a>
  &nbsp; · &nbsp;
  <a href="https://scifile.cn/guide/">使用指南</a>
  &nbsp; · &nbsp;
  <a href="https://github.com/geng-152/SciFile/issues">反馈与建议</a>
</p>

<p align="center"><sub>Windows 10 / 11 x64　·　免费开源　·　离线可用</sub></p>

![SciFile 双栏对照测量数据和分析图，右侧显示图表预览和笔记](assets/workspace.webp)

## 主要功能

- **双栏浏览**　在同一窗口对照原始数据、分析图和报告。
- **分类检索**　用标签、笔记和自定义属性记录实验条件，按关键词或属性筛选文件。
- **来源追溯**　关联数据、图表和报告，在关系图中查看文件之间的联系。
- **项目备份**　将文件和整理信息一起打包为 ZIP，解压后可作为独立项目打开。

## 安装与使用

1. 从 [GitHub Releases](https://github.com/geng-152/SciFile/releases) 下载以 `-Setup.exe` 结尾的文件，双击安装。
2. 在欢迎页选择「新建项目」，选一个存放资料副本的文件夹。
3. 再次打开时选「打开已有项目」。移动项目请先关闭软件，连同 `.scifile` 一起移动整个文件夹。

## 反馈与建议

遇到问题或有改进建议，欢迎发邮件到 <confusion_geng@protonmail.com>，或在 [GitHub Issues](https://github.com/geng-152/SciFile/issues) 公开讨论。

---

<details>
<summary>从源码构建</summary>

准备 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10)、MSVC x64 C++ 工具和 Windows SDK。在仓库根目录运行 PowerShell。

```powershell
dotnet restore SciFile.slnx
dotnet build SciFile.slnx -c Debug --no-restore
& '.\src\SciFile.App\bin\Debug\net10.0-windows10.0.19041.0\SciFile.exe'
```

打包另需 [Inno Setup 6.7.4](https://jrsoftware.org/inno-setup/downloads) 和[简体中文翻译](https://jrsoftware.org/innosetup/translations)。按本机位置调整最后一行的两处工具路径。

```powershell
$out = Join-Path $PWD ('artifacts\' + [guid]::NewGuid().ToString('N'))
$dir = Join-Path $out 'SciFile'
dotnet publish src\SciFile.App\SciFile.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false -p:PublishReadyToRun=false -o $dir
.\tools\check-publish.ps1 -PublishedDirectory $dir
.\tools\build-installer.ps1 -PublishedDirectory $dir -OutputDirectory (Join-Path $out 'setup') -Compiler ..\Inno6\ISCC.exe -ChineseLanguage ..\ChineseSimplified.isl
```

</details>

<details>
<summary>许可与致谢</summary>

© 2026 SciFile contributors · [GPL-3.0-only](src/SciFile.App/Help/GPL-3.0.txt) · [第三方许可](src/SciFile.App/Help/ThirdPartyNotices.txt)

截图根据 Fisher, R. (1936) 的 [Iris 数据集](https://doi.org/10.24432/C56C76) 分组、统计并绘图。数据来自 UCI Machine Learning Repository，采用 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) 许可。

</details>
