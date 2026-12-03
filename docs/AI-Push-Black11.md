# Black11 远程推送指令

以后需要推送时，把下面的指令交给 AI：

```text
请把本机 D:\work\business\wowespidf\artifacts\black11\app 中的最新应用同步到远端。默认不要更新 Json；只有我本次明确要求更新 Json 时，才同步 Json 目录：

- SSH：nick@192.168.0.110
- 私钥：Join-Path $env:USERPROFILE '.ssh\id_ed25519_nick_1921680110'
- 本地 app：D:\work\business\wowespidf\artifacts\black11\app
- 远端 app：D:\game\black11\app
- 本地 Json（仅在本次明确要求时）：D:\work\business\wowespidf\artifacts\black11\Json
- 远端 Json（仅在本次明确要求时）：D:\game\black11\Json

只推送内容确实不同的文件：对本地文件和远端对应文件比较 SHA256，只上传远端缺失或 SHA256 不同的文件。不要用修改时间或文件大小代替哈希判断，也不要重新上传哈希相同的文件。

保留本地和远端的配置与运行数据：app 目录跳过 appsettings*.json、addon_config.json、frame_config.json、data_config.json、decision-settings.json、input-backend.json、*.pdb、*.log，以及 logs、training-data 目录。不要删除远端独有文件。若我本次明确要求更新 Json，则对 Json 目录内文件同样按 SHA256 比较并只传缺失或内容不同的文件；否则完全跳过 Json。

覆盖 app 文件前先检查远端 app 是否正在运行；如果正在运行，不要结束进程，停止并告知我需要先关闭应用。用临时压缩包传输以正确处理带空格的文件名，临时文件使用唯一名称并在完成后清理。

上传后在远端重新计算每个已传文件的 SHA256，确认与本地一致。任何哈希获取或校验失败都要停止并报告，不要宣称推送成功。不要重新构建项目，除非我明确要求重新生成。

完成后简要报告本次涉及目录的实际上传文件数和校验结果，以及是否跳过了正在运行的应用。不要列出未变化文件。
```
