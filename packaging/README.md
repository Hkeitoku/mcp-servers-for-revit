# RevitMCP package

このパッケージは、対応するRevit年版を選択して、その年版のアドインとMCPサーバーをインストールします。ACCへのアップロードやAIクライアント設定の自動変更は行いません。

## Requirements

- Windows 10/11, Autodesk Revit 2020-2026, and Node.js 20 or newer.
- Network access during setup so npm can install the locked production dependencies.
- Close Revit before install or uninstall. The scripts never terminate Revit.

## Install

1. ZIPをローカルフォルダへ展開します。
2. `install.bat`（または `install.ps1`）を実行します。
3. 表示された画面で使用するRevitのバージョンを選びます。インストール済みのRevitを優先して表示します。
4. 選択した年版の `.addin` とDLLだけが `%AppData%\Autodesk\Revit\Addins\<年版>\` に配置されます。
5. AIクライアントへMCPサーバーを登録します。

AIクライアントの設定例：

```json
{
  "mcpServers": {
    "revit": {
      "command": "node",
      "args": ["C:\\Users\\<ユーザー名>\\AppData\\Local\\RevitMCP\\servers\\<VERSION>\\build\\index.js"],
      "env": { "REVIT_HOST": "127.0.0.1", "REVIT_PORT": "8080" }
    }
  }
}
```

`<ユーザー名>` と `<VERSION>` を自分の環境に合わせて置き換えてください。AIクライアントごとの設定場所と再起動方法は、それぞれのMCP設定画面または説明書を確認してください。

6. 選択した年版のRevitを起動し、確認が出た場合はアドインを読み込みます。
7. AIクライアントを起動または再起動し、Revitツールが表示されることを確認します。

## Uninstall and recovery

Close Revit and run `uninstall.ps1`. It removes only files recorded by this installer and only removes server files whose hashes still match the installed copies. Files that were replaced are restored from a timestamped backup under `%LOCALAPPDATA%\RevitMCP\backups`. AI-client settings are not changed.

## Dynamo extension

Dynamo is intentionally not included by default. The current working-tree extension project targets a different .NET runtime than Revit 2026's .NET 8 host. Do not package a Dynamo extension until its target is verified as compatible. A compatible package can later be included explicitly by the package builder.

## Limitations

- インストールできる年版は、パッケージに含まれるRevit 2020-2026のpayloadに限られます。
- インストールとロールバックはファイル単位です。AIクライアントの設定は自動変更しません。
- インストール後は、選択した年版のRevitを起動して動作確認してください。
