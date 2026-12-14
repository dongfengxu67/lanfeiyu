# 蓝飞鱼水质人工标注 / Lanfeiyu Photo Labeling Tool

![icon](assets/icon.png)

一个极简的 Windows 照片五维人工标注工具：单文件、免安装、打开就能标。
A minimal Windows tool for manual five-dimension photo labeling: single file, no installation, open and label.

为景观鱼池水质照片标注而生——给每张照片的清澈、发绿、发黄、颗粒、综合五个维度打 1–5 分（1 最好，5 最差），保存后照片自动改名并移入「已标注」文件夹，文件名本身就是标注记录，不需要数据库。

Built for labeling landscape pond water-quality photos — score each photo on five dimensions (clarity, greenness, yellowness, particles, overall; 1 = best, 5 = worst). On save, the photo is renamed and moved into a `已标注` (labeled) folder. The filename itself is the label record; no database needed.

## 功能 / Features

- 五维 1–5 分评分，点选或鼠标滚轮调档 / Five-dimension 1–5 scoring by click or mouse wheel
- 保存即改名归档，自动跳到下一张未标注 / Save renames and archives the photo, then jumps to the next unlabeled one
- 未标全拦截：任一维度没打分不能保存 / Incomplete labels are blocked with a prompt
- 删除进隔离目录，可撤销恢复，不直接进回收站 / Delete moves photos to a quarantine folder with undo, never straight to the recycle bin
- 删除先记账后移动，断电/崩溃后重启可恢复 / Delete journals before moving; recovery records survive restarts
- 单实例限制，避免两个窗口同时改同一批照片 / Single-instance lock
- 登录用户名写入文件名后缀，多人标注可区分 / Login username is appended to filenames so multiple labelers stay distinguishable
- 提示音开关：点选评分有短音，保存无声 / Optional click sounds on scoring, silent on save
- 薄进度条带百分比；深色界面；小屏幕右侧面板可滚动 / Thin progress bar with percentage; dark UI; scrollable side panel for small screens
- 导入只记录路径，按需解码当前图片，大批量导入不卡 / Import records paths only and decodes on demand
- 重新导入已标注文件夹可恢复分数和进度；旧版「发黑」标签不自动映射为「发黄」，需人工重标 / Re-importing a labeled folder restores scores and progress; legacy labels are never silently remapped

## 文件名格式 / Filename format

```
原名 + 清澈X发绿X发黄X颗粒X综合X + 用户名 + 扩展名
0001清澈1发绿1发黄1颗粒1综合1XU.jpg
```

## 使用方法 / Usage

1. 双击 `蓝飞鱼标注2.4.exe`（见 Releases），登录用户名（默认 XU，可改汉字/字母/数字）。
2. 「开始 → 导入文件/导入文件夹」选择照片。
3. 右侧五维点选 1–5 分，或把鼠标放在按钮上滚轮调档。
4. 点「保存并下一张」，照片改名移入原目录下的「已标注」文件夹。
5. 「编辑」菜单可上一张/下一张、删除图片、撤销删除。

1. Run the exe from Releases and log in with a username.
2. Import photos or a folder from the Start menu.
3. Score the five dimensions on the right by clicking or scrolling.
4. Save — the photo is renamed into the `已标注` folder and the next photo opens.

> 注意：保存会移动并重命名原文件。标注重要照片前请先备份，或在副本上操作。
> Note: saving moves and renames the original file. Back up important photos first, or work on copies.

## 编译 / Build

需要 Windows 自带 .NET Framework 4.8 的 csc，无需 Visual Studio：

```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /codepage:65001 /target:winexe /out:蓝飞鱼标注2.4.exe /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Microsoft.VisualBasic.dll Program.cs
```

源码为单个 `Program.cs`（C# WinForms，.NET Framework 4.8）。预编译 exe 请从 GitHub Releases 下载，不提交进仓库。
The source is a single `Program.cs` (C# WinForms, .NET Framework 4.8). Download the prebuilt exe from GitHub Releases.

## 适用场景 / Use cases

- 鱼池/景观水水质照片分级标注，为水质识别模型准备训练数据
- 任何需要人工五维打分、并希望标注结果随文件走的照片整理工作

- Grading pond water-quality photos to build training data for water-quality models
- Any photo-sorting task that needs manual five-dimension scores stored in filenames

## 许可证 / License

MIT，见 [LICENSE](LICENSE)。
