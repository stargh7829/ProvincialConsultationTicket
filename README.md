# 省人社运维协同咨询工单工具

## 项目定位

这是面向省人社运维协同平台的一款独立 Windows 工具，与市技术支持批量提交工具分开维护。

团队日常需要把技术支持问题整理成咨询工单，再由发起账号提交并转办、处理账号审核。此工具的目标是让同一位操作人员一次导入 Excel 后，分角色完成整批工单流程，同时保留批次、工单编号、操作状态和日志，减少重复录入与人工对单。

v0.3.8 是本项目的首个公开版本，提供双账号隔离、批次导入、批量提交转办、批量审核和可核对的运行记录。

## 首版可以做什么

- 导入并校验咨询工单 Excel，保存批次快照和每条工单的处理进度；启动后默认选中最近导入的批次，也可选择历史批次。
- 发起账号和处理账号使用各自独立的浏览器配置，登录状态互不覆盖；两边共用批次和工单进度。
- 发起账号逐条或按批次提交并转办。默认转办给蔡依宁，提交前可更改转办人。
- 处理账号逐条或按批次审核，系统按工单编号核对平台的实际处理结果。
- 操作前核对当前角色账号的登录状态；结果不明确时暂停该条并支持只读核验，避免自动重复写入。
- 查看本机日志和工单状态，方便追踪已提交、待审核、已审核和待核验项目。

本工具服务于咨询工单的导入、提交转办、审核和过程跟踪。操作人员仍需完成验证码，并在省平台确认实际写入。

## 下载和图文手册

- [下载 v0.3.8 Windows 便携版（ZIP，含 PDF 操作手册）](https://github.com/stargh7829/ProvincialConsultationTicket/releases/download/v0.3.8/ProvincialConsultationTicket-v0.3.8-win-x64.zip)
- [查看 PDF 操作手册](docs/操作手册/省人社运维协同咨询工单操作手册-v0.3.8.pdf)
- [下载可编辑 Word 操作手册](docs/操作手册/省人社运维协同咨询工单操作手册-v0.3.8.docx)

本仓库和 Release 均为公开内容，任何人无需登录 GitHub 即可访问。下载便携 ZIP 后解压，运行 ProvincialConsultation.exe；详细步骤请阅读 PDF 手册。

## 本机数据

账号绑定信息使用 Windows 本机保护机制保存。发起账号和处理账号的浏览器用户数据彼此独立；导入文件快照、工单进度和运行日志保存在当前 Windows 用户的本机应用数据目录中。

## 开发与构建

项目使用 .NET 8 和 WPF。仓库内 global.json 固定 SDK 版本。

在 Windows PowerShell 7 中从仓库根目录运行：

    dotnet test .\TechSupportBatchSubmitter.sln
    dotnet build .\TechSupportBatchSubmitter.sln -c Release
    pwsh -File .\scripts\build-portable.ps1 -OutputDirectory .\artifacts

便携 ZIP 会包含 ProvincialConsultation.exe 和 PDF 操作手册。账号密码、验证码及本机运行数据不会随源码或便携包提供。
