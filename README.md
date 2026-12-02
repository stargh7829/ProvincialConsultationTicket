# 省人社运维协同咨询工单工具

面向省人社运维协同平台的 Windows 咨询工单导入、提交转办与审核工具。它是独立产品，不属于市技术支持批量提交工具的产品分支。

## 直接下载

- [下载 v0.3.8 Windows 便携版（ZIP，含 PDF 操作手册）](https://github.com/stargh7829/ProvincialConsultationTicket/releases/download/v0.3.8/ProvincialConsultationTicket-v0.3.8-win-x64.zip)
- [查看 PDF 操作手册](docs/操作手册/省人社运维协同咨询工单操作手册-v0.3.8.pdf)
- [下载可编辑 Word 操作手册](docs/操作手册/省人社运维协同咨询工单操作手册-v0.3.8.docx)

本仓库及 Release 为公开内容，可直接访问和下载，无需登录 GitHub。便携版解压后运行 ProvincialConsultation.exe；首次操作前请阅读 PDF 手册。

## 工作流程

- 导入 Excel 后在同一批次中检查工单并保存处理进度。
- 发起账号和处理账号各自使用独立的浏览器配置，批次和工单列表由两个区域共享。
- 发起账号可逐条或按批次提交并转办，默认转办给蔡依宁，操作前可以修改转办人。
- 处理账号可逐条或按批次审核，并按工单编号核对平台处理结果。
- 平台登录、工单操作和批次状态均在本机分别记录；遇到结果不明时暂停并核验，避免自动重复写入。

操作手册说明账号绑定、登录、Excel 导入、批量提交流程、批量审核流程，以及各辅助按钮的用途。

## 本机数据

账号绑定信息使用 Windows 本机保护机制保存。发起账号与处理账号的浏览器用户数据目录彼此独立；导入文件快照、工单进度和运行日志保存在当前 Windows 用户的本机应用数据目录中。

## 开发与构建

项目使用 .NET 8 和 WPF。仓库内 global.json 固定 SDK 版本。

在 Windows PowerShell 7 中从仓库根目录运行：

    dotnet test .\TechSupportBatchSubmitter.sln
    dotnet build .\TechSupportBatchSubmitter.sln -c Release
    pwsh -File .\scripts\build-portable.ps1 -OutputDirectory .\artifacts

便携 ZIP 会包含 ProvincialConsultation.exe 和 PDF 操作手册。账号密码、验证码及本机运行数据不会随源码或便携包提供。
