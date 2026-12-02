# 项目工作规则（每次回答前必读）

> 这些是用户明确强调过的要求，优先级高于一般习惯。每次动手前先对照检查。

## 1. 版本号规则

- **同一个问题的修复，整个处理过程只 +1 一次版本号**；
- 中间迭代（补丁、调试、试错）**不要**改 VERSION；
- 处理完、用户确认 OK 之后才 +1；
- 举例：设置页滚动问题从 1.1.52 开始，期间所有迭代都保持 1.1.52，不要加号。

## 2. 改代码的方式

- **修改 C# 代码只用 `edit` / `write` 工具，禁止用 python 脚本批量改**；
- 理由：脚本改 C# 多次把文件写坏、搅乱行尾（CRLF），代价远大于收益；
- 文件行尾约定：`MainWindow.xaml(.cs)`、`StreamWindow.xaml(.cs)`、`native/*.cpp` 用 CRLF；
- 改完确认：行数合理、关键方法还在、能编译。

## 3. 排障顺序

- **遇到问题先审查代码，不要先打补丁**；
- 先读完整实现，找设计/逻辑层面的错误（状态不同步、事件通路、命中测试等）；
- 补丁（clamp / 特判 / 重试）只能在根因确认后作为保险，不能替代修复；
- 加日志定位时，先确认日志路径可写（Program Files 不可写，用 %LOCALAPPDATA%）。

## 4. 打包与安装

- 打包命令：`powershell -ExecutionPolicy Bypass -File tools\package-release.ps1`（自动清 bin/obj + 全量编译 + 出包）；
- **打包完直接静默安装**：`MoonlightForPC-Setup-<ver>.exe /silent`；
- 安静安装需要管理员权限；当前会话若禁止 UAC 提权（approval prompts disabled），要说明并让用户手动安装；
- 安装前先杀掉 `MoonlightWinUI` 进程，等 2-3 秒再装，否则静默安装会失败。

## 5. 网络与代理

- GitHub 推送/上传**先试直连**（`--noproxy '*'` / `-c http.proxy=`），多数情况能通；
- 直连失败才启动 FlClash：`D:\Program Files\FlClash\FlClash.exe`，等 `127.0.0.1:7890` 起来；
- 端口起来仍不通 → 全局发 **Ctrl+N**（FlClash 切换代理的热键，已实测有效）后重试。

## 6. 回答风格

- **保持简洁**：短句、结论先行、不铺陈；
- 修改类回答：说明「改了什么 + 为什么 + 怎么验证」，不要长篇复述代码。

## 7. 发布流程

1. 用户确认功能 OK；
2. `VERSION` +1（按规则 1）；
3. 打包（规则 4）；
4. `app-push` 分支同步本体 → push main（只推应用本体，不含安装器/工具链）；
5. 创建 Release + 上传安装包，之前的 Release 标 Pre-release；
6. README / Release 正文写清修复项。
