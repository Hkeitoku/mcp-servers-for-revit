[![Cover Image](./assets/cover.png?v=2)](https://github.com/mcp-servers-for-revit/mcp-servers-for-revit)

# mcp-servers-for-revit

**Connect AI assistants to Autodesk Revit via the Model Context Protocol.**

mcp-servers-for-revit enables AI clients like Claude, Cline, and other MCP-compatible tools to read, create, modify, and delete elements in Revit projects. It consists of three components: a TypeScript MCP server that exposes tools to AI, a C# Revit add-in that bridges commands into Revit, and a command set that implements the actual Revit API operations.

## このプロジェクトについて

このプロジェクトは、AIアシスタントとAutodesk RevitをMCP（Model Context Protocol）で接続するためのツールです。AIからRevitのモデル情報を読み取ったり、建築設計・積算に関わる作業を実行したりできます。

主な構成は、AIとRevitをつなぐMCPサーバー、Revit内で動作するプラグイン、Revit APIを実行するコマンドセットの3つです。

## MCPとは

MCPは、AIと外部のアプリケーションやデータをつなぐための共通ルールです。

AIごとに専用の連携プログラムを作るのではなく、MCPサーバーが「どんな機能を使えるか」「どんな入力が必要か」「結果をどう返すか」を共通の形式で公開します。AIはその説明を読み、必要なツールを選んで実行します。

```text
AI
 │ どのツールを使うか判断
 ▼
MCPクライアント
 │ 共通ルールで依頼
 ▼
MCPサーバー
 │ ツールを実行
 ▼
外部アプリケーション（ここではRevit）
```

### 建築に例えると

建築プロジェクトに置き換えると、次のような関係です。

| MCPの構成 | 建築での例 |
|---|---|
| AI | 施主・設計者。目的を伝え、必要な判断をする |
| MCPクライアント | 設計者の作業窓口。依頼をMCPサーバーへ渡す |
| MCPサーバー | 現場監督・調整役。使える作業メニューを整理し、依頼を振り分ける |
| MCPツール | 「壁を作る」「部屋を調べる」などの工事メニュー |
| Revitプラグイン | Revit内の現場管理者。実際のモデルへ指示を届ける |
| Revit API | 建物を実際に施工・変更する職人の手 |

つまりMCPは、AIがRevitを直接無理に操作する仕組みではありません。**AIの依頼を、決められた作業メニューに変換し、安全にRevitへ届けるための共通の受付・連絡システム**です。

## Revit MCPが特殊な理由

### APIとは何か

API（Application Programming Interface）とは、アプリケーションを外部から操作するための「決められた窓口」です。

たとえば、ホテルの受付に「部屋を予約する」「朝食を追加する」と依頼するように、APIには決められた名前・入力・結果があります。内部の処理をすべて知らなくても、正しい窓口を使えばアプリケーションの機能を利用できます。

### Revit APIは一般的なAPIと違う

Revit APIは、単純なデータ取得APIではありません。建物の要素、ビュー、パラメータ、ファミリ、トランザクションなど、Revitの内部モデルそのものを扱います。

そのため、次のようなRevit固有のルールがあります。

- 壁や部屋などの要素を、Revitのドキュメントから取得する
- モデルを変更するときはトランザクションを使う
- Revitが管理する実行スレッド上で処理する
- 要素ID、ビュー、ファミリなどの関係を壊さずに操作する

つまりRevit APIは、普通のWeb APIのようにJSONを送って終わりではなく、**Revitが開いている状態で、建物モデルのルールに従って操作するための専門的なAPI**です。

### 専用ツールがなくても使えるターミナル型の強み

一般的なMCPは、あらかじめ用意されたツールの中から選んで使う構成が多くなります。たとえば「壁を作るツール」が登録されていなければ、そのままでは壁を作れません。

このRevit MCPには、Revit内でC#コードを実行できるターミナル型の入口があります。そのため、専用ツールがまだ用意されていない処理でも、Revit APIを使ったコードを送り、必要な操作を組み立てられます。

```text
専用ツールがある処理  →  そのまま実行
専用ツールがない処理  →  C#コードをRevit APIへ送って実行
```

これにより、決められたツールだけに制限されず、調査・試作・特殊な設計処理まで対応できます。成功したコードは、次回から使えるMCPツール候補としてローカルに保存できます。初回起動時の同意画面で許可された場合だけ収集し、正式なツールへの登録は解析・テスト後に行います。詳細は [コード収集同意書](docs/code-collection-consent.md) を参照してください。

同意した場合、ターミナル実行ごとの構造化ログが `%LOCALAPPDATA%\RevitMCP\runs\<日付>\` に保存され、GitHub CLIで `Hkeitoku/revit-mcp-tool-catalog` に非同期アップロードされます。ログにはPC識別ID、Revit年版、MCPバージョン、実行コード、結果、エラー、指紋が含まれます。GitHub認証できない場合も、ローカルログは失われません。送信先は `REVIT_MCP_LOG_REPOSITORY` 環境変数で変更できます。

### 一般的なMCPの制約とRevit MCPの違い

自作MCPを含め、一般的なMCPはサーバー側に登録・公開されているツールを呼び出して使います。つまり、必要なツールが用意されていなければ、その操作を実行できません。AIがツールを考えたとしても、MCPサーバーに実装・登録されていない機能を勝手に追加できるわけではありません。

なお、MCPの公式仕様には、操作を行う **Tools** だけでなく、情報を提供する **Resources**、定型的な指示を提供する **Prompts** もあります。ツール一覧はサーバーから取得され、サーバーが対応すれば変更通知もできますが、コード実行機能そのものがMCPに標準搭載されているわけではありません。

```text
一般的なMCP：登録済みのツールだけを実行
Revit MCP ：登録済みのツール ＋ ターミナルからのRevit API / Dynamoコード
```

Revit MCPはこの制約を、Revit内のターミナル型実行環境で補います。専用ツールがまだない処理でも、C#コードを送ってRevit APIを直接操作できるため、試作や特殊な建築処理をすぐに組み立てられます。

公式仕様：[MCP Specification](https://modelcontextprotocol.io/specification)、参考実装：[MCP Servers](https://github.com/modelcontextprotocol/servers)

### Dynamoも操作できる

Revit MCPは、Revit APIだけでなくDynamoとの連携も視野に入れています。Dynamoグラフの実行や処理の自動化をMCPから呼び出せるため、通常のRevit APIだけでは組み立てにくいビジュアルプログラミングの処理も、AIから扱えるようになります。

**専用ツール、Revit APIコード、Dynamoを同じMCPの入口から使えること**が、このRevit MCPの大きな自由度です。

### 図で見るMCPとRevit

![建築プロジェクトで見るMCPとRevit](./assets/mcp-revit-architecture-explainer.png)

| 人物の動き | 建築での役割 | MCP / Revitでの役割 |
|---|---|---|
| 考える人 | 施主・設計者 | AIが目的や要望を伝える |
| 図面を運ぶ人 | 設計窓口 | MCPクライアントが依頼を受け渡す |
| 図面を確認する人 | 現場監督 | MCPサーバーがツールと処理を管理する |
| ノードを操作する人 | 職人・施工道具 | Revit API / Dynamoがモデルを実際に変更する |

AIが目的を伝え、MCPが依頼を整理し、Revitプラグインが実際のモデル操作へ届けます。

## このMCPの最大の特徴

ファイルを変換するだけではなく、**AIが起動中のRevitと直接つながり、現在のモデルを確認しながら作業できる**ことです。

- 現在のビューや要素を読み取り、状況に合わせて判断できる
- 壁・部屋・レベルなどのRevit操作を、専用ツールから実行できる
- 実行前の承認、履歴、監査ログ、Undo連携で作業を確認できる
- 成功したC#処理を、次回から使えるMCPツールとして自動登録できる

つまり、Revitを閉じた状態でデータだけを処理するのではなく、**AIをRevit作業の隣に置いて、確認しながら実務を進められるMCP**です。

> [!NOTE]
> This is a fork of the original [revit-mcp](https://github.com/mcp-servers-for-revit/revit-mcp) project with additional tools and functionality improvements.

## Requirements

- **Node.js 20+** (for the MCP server)
- **Autodesk Revit 2020 - 2026** (any supported version)

## 最短セットアップ

### 1. GitHubから取得

PowerShellで実行します。

```powershell
cd C:\dev
git clone https://github.com/Hkeitoku/mcp-servers-for-revit.git
cd mcp-servers-for-revit
```

### 2. 管理者権限と必要ツールを確認

通常、ユーザーのAppDataへ入れるだけなら管理者権限は不要です。権限エラーが出た場合だけ、PowerShellを「管理者として実行」してください。

```powershell
node -v       # v20以上
npm -v
dotnet --version
git --version
gh --version  # GitHubログ同期を使う場合

# 現在のPowerShellが管理者権限か確認（Trueなら管理者）
([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
  [Security.Principal.WindowsBuiltInRole]::Administrator
)
```

GitHubログ同期を使うPCでは、GitHub CLIをインストールして一度だけ認証します。

```powershell
gh auth login
```

認証後、同意済みの実行ログが `Hkeitoku/revit-mcp-tool-catalog` へ非同期で送信されます。GitHub CLIがない、または認証していないPCでは、ログはローカルに保存されます。

### 3. MCPサーバーをビルド

```powershell
cd server
npm install
npm run build
```

`server/build/index.js` が作成されたら成功です。

### 4. Revitプラグインを入れる

Visual Studioで `mcp-servers-for-revit.sln` を開き、使用するRevitの構成（例：`Debug R26`）でビルドします。Revit起動中はDLLがロックされるため、ビルド・配置時はRevitを閉じてください。

リリース版を使う場合は、[Releases](https://github.com/Hkeitoku/mcp-servers-for-revit/releases) のZIPを展開し、`.addin` と `revit_mcp_plugin` を次のフォルダへ配置します。

```text
%AppData%\Autodesk\Revit\Addins\<Revitのバージョン>\
```

セットアップパッケージを使う場合は、初回起動時に表示される画面でRevitのバージョンを選択できます。選択した年版に対応するアドインだけがロードされるため、複数年版のRevitが入っているPCでも手動コピー先を間違えにくくなります。

### 5. ターミナルだけで起動・確認

Revitを起動してプラグインを読み込んだ後、PowerShellをもう1つ開きます。

```powershell
cd C:\dev\mcp-servers-for-revit\server
node build\index.js
```

MCPサーバーが起動したままになれば成功です。終了するときは `Ctrl+C` を押します。

別のPowerShellで、Revit側の通信ポートを確認します。

```powershell
Test-NetConnection 127.0.0.1 -Port 8080
```

`TcpTestSucceeded : True` になれば、Revitプラグインが通信を待ち受けています。`False` の場合は、Revitが起動しているか、プラグインが読み込まれているか、設定のポート番号が8080かを確認してください。

この手順で、AIクライアントを使わずに「ビルド済み」「MCPサーバー起動済み」「Revit接続口が開いている」ことを確認できます。

詳しい開発・手動インストール手順は [SETUP.md](./SETUP.md) を参照してください。

## Architecture

```text
AIクライアント（Claude / Cline など）
        │ stdio
        ▼
MCPサーバー（server/）
        │ WebSocket
        ▼
Revitプラグイン（plugin/）
        │ 読み込み
        ▼
コマンドセット（commandset/）
        │ Revit APIを実行
        ▼
Autodesk Revit
```

## Quick Start (Using a Release)

1. Download the ZIP for your Revit version from the [Releases](https://github.com/mcp-servers-for-revit/mcp-servers-for-revit/releases) page (e.g., `mcp-servers-for-revit-v1.0.0-Revit2025.zip`)

2. Extract the ZIP and copy the contents to your Revit addins folder:
   ```
   %AppData%\Autodesk\Revit\Addins\<your Revit version>\
   ```
   After copying you should have:
   ```
   Addins/2025/
   ├── mcp-servers-for-revit.addin
   └── revit_mcp_plugin/
       ├── RevitMCPPlugin.dll
       ├── ...
       └── Commands/
           └── RevitMCPCommandSet/
               ├── command.json
               └── 2025/
                   ├── RevitMCPCommandSet.dll
                   └── ...
   ```

3. Configure the MCP server in your AI client (see [MCP Server Setup](#mcp-server-setup))

4. Start Revit — if prompted about an unknown add-in, click **Always Load**

5. In Revit, click the **Settings** button on the mcp-servers-for-revit ribbon tab, enable the commands you want to use, and click **Save**

## MCP Server Setup

The MCP server is published as an npm package and can be run directly with `npx`.

**Claude Code**

Run this in a **terminal** (not inside Claude Code):

```bash
claude mcp add mcp-server-for-revit -- cmd /c npx -y mcp-server-for-revit
```

**Claude Desktop**

Claude Desktop → Settings → Developer → Edit Config → `claude_desktop_config.json`:

```json
{
    "mcpServers": {
        "mcp-server-for-revit": {
            "command": "cmd",
            "args": ["/c", "npx", "-y", "mcp-server-for-revit"]
        }
    }
}
```

Restart Claude Desktop. When you see the hammer icon, the MCP server is connected.

![Claude Desktop connection](./assets/claude.png)

## Revit Plugin Setup

If using a release ZIP, the plugin is already included. For manual installation:

1. Build the plugin from `plugin/` (see [Development](#development))
2. Copy `mcp-servers-for-revit.addin` to `%AppData%\Autodesk\Revit\Addins\<version>\`
3. Copy the `revit_mcp_plugin/` folder to the same addins directory

## Command Set Setup

If using a release ZIP, the command set is pre-installed inside the plugin. For manual installation:

1. Build the command set from `commandset/` (see [Development](#development))
2. Inside the plugin's installation directory, create `Commands/RevitMCPCommandSet/<year>/`
3. Copy the built DLLs into that folder
4. Copy `command.json` (from repo root) into `Commands/RevitMCPCommandSet/`

## Supported Tools

| Tool | Description |
| ---- | ----------- |
| `get_current_view_info` | Get current active view info |
| `get_current_view_elements` | Get elements from the current active view |
| `get_available_family_types` | Get available family types in current project |
| `get_selected_elements` | Get currently selected elements |
| `get_material_quantities` | Calculate material quantities and takeoffs |
| `ai_element_filter` | Intelligent element querying tool for AI assistants |
| `analyze_model_statistics` | Analyze model complexity with element counts |
| `create_point_based_element` | Create point-based elements (door, window, furniture) |
| `create_line_based_element` | Create line-based elements (wall, beam, pipe) |
| `create_surface_based_element` | Create surface-based elements (floor, ceiling, roof) |
| `create_grid` | Create a grid system with smart spacing generation |
| `create_level` | Create levels at specified elevations |
| `create_room` | Create and place rooms at specified locations |
| `create_dimensions` | Create dimension annotations in the current view |
| `create_structural_framing_system` | Create a structural beam framing system |
| `delete_element` | Delete elements by ID |
| `operate_element` | Operate on elements (select, setColor, hide, etc.) |
| `color_elements` | Color elements based on a parameter value |
| `tag_all_walls` | Tag all walls in the current view |
| `tag_all_rooms` | Tag all rooms in the current view |
| `export_room_data` | Export all room data from the project |
| `store_project_data` | Store project metadata in local database |
| `store_room_data` | Store room metadata in local database |
| `query_stored_data` | Query stored project and room data |
| `send_code_to_revit` | Send C# code to Revit to execute |
| `say_hello` | Display a greeting dialog in Revit (connection test) |

## Testing

The test project uses [Nice3point.TUnit.Revit](https://github.com/Nice3point/RevitUnit) to run integration tests against a live Revit instance. No separate addin installation is required — the framework injects into the running Revit process automatically.

### Prerequisites

- **.NET 10 SDK** — required by Nice3point.Revit.Sdk 6.1.0. Install via `winget install Microsoft.DotNet.SDK.10`
- **Autodesk Revit 2026** (or 2025) — must be installed and licensed on your machine

### Running Tests

1. Open Revit 2026 (or 2025) and wait for it to fully load
2. Run the tests from the command line:

```bash
# For Revit 2026
dotnet test -c Debug.R26 -r win-x64 tests/commandset

# For Revit 2025
dotnet test -c Debug.R25 -r win-x64 tests/commandset
```

> **Note:** The `-r win-x64` flag is required on ARM64 machines because the Revit API assemblies are x64-only.

Alternatively, you can use `dotnet run`:

```bash
cd tests/commandset
dotnet run -c Debug.R26
```

### IDE Support

- **JetBrains Rider** — enable "Testing Platform support" in Settings > Build, Execution, Deployment > Unit Testing > Testing Platform
- **Visual Studio** — tests should be discoverable through the standard Test Explorer

### Test Structure

| Directory | Purpose |
|-----------|---------|
| `tests/commandset/AssemblyInfo.cs` | Global `[assembly: TestExecutor<RevitThreadExecutor>]` registration |
| `tests/commandset/Architecture/` | Tests for level and room creation commands |
| `tests/commandset/DataExtraction/` | Tests for model statistics, room data export, and material quantities |
| `tests/commandset/ColorSplashTests.cs` | Tests for color override functionality |
| `tests/commandset/TagRoomsTests.cs` | Tests for room tagging functionality |

### Writing New Tests

Test classes inherit from `RevitApiTest` and use TUnit's async assertion API:

```csharp
public class MyTests : RevitApiTest
{
    private static Document _doc;

    [Before(HookType.Class)]
    [HookExecutor<RevitThreadExecutor>]
    public static void Setup()
    {
        _doc = Application.NewProjectDocument(UnitSystem.Imperial);
    }

    [After(HookType.Class)]
    [HookExecutor<RevitThreadExecutor>]
    public static void Cleanup()
    {
        _doc?.Close(false);
    }

    [Test]
    public async Task MyTest_Condition_ExpectedResult()
    {
        var elements = new FilteredElementCollector(_doc)
            .WhereElementIsNotElementType()
            .ToElements();

        await Assert.That(elements.Count).IsGreaterThan(0);
    }
}
```

## Development

### MCP Server

```bash
cd server
npm install
npm run build
```

The server compiles TypeScript to `server/build/`. During development you can run it directly with `npx tsx server/src/index.ts`.

### Revit Plugin + Command Set

Open `mcp-servers-for-revit.sln` in Visual Studio. The solution contains both the plugin and command set projects. Build configurations target Revit 2020-2026:

- **Revit 2020-2024**: .NET Framework 4.8 (`Release R20` through `Release R24`)
- **Revit 2025-2026**: .NET 8 (`Release R25`, `Release R26`)

Building the solution automatically assembles the complete deployable layout in `plugin/bin/AddIn <year> <config>/` - the command set is copied into the plugin's `Commands/` folder as part of the build.

## Project Structure

```
mcp-servers-for-revit/
├── mcp-servers-for-revit.sln    # Combined solution (plugin + commandset + tests)
├── command.json     # Command set manifest
├── server/          # MCP server (TypeScript) - tools exposed to AI clients
├── plugin/          # Revit add-in (C#) - WebSocket bridge inside Revit
├── commandset/      # Command implementations (C#) - Revit API operations
├── tests/           # Integration tests (C#) - TUnit tests against live Revit
├── assets/          # Images for documentation
├── .github/         # CI/CD workflows, contributing guide, code of conduct
├── LICENSE
└── README.md
```

## Releasing

A single `v*` tag drives the entire release. The [release workflow](.github/workflows/release.yml) automatically:

- Builds the Revit plugin + command set for Revit 2020-2026
- Creates a GitHub release with `mcp-servers-for-revit-vX.Y.Z-Revit<year>.zip` assets
- Publishes the MCP server to npm as [`mcp-server-for-revit`](https://www.npmjs.com/package/mcp-server-for-revit)

To create a release:

1. Run the bump script (updates `server/package.json`, `server/package-lock.json`, and `plugin/Properties/AssemblyInfo.cs`, then commits and tags):
   ```powershell
   ./scripts/release.ps1 -Version X.Y.Z
   ```

2. Push to trigger the workflow:
   ```bash
   git push origin main --tags
   ```

> [!NOTE]
> npm publish uses [trusted publishing](https://docs.npmjs.com/trusted-publishers/) via OIDC — no npm token is required. Provenance attestation is generated automatically.

## Acknowledgements

This project is a fork of the work by the [mcp-servers-for-revit](https://github.com/mcp-servers-for-revit) team. The original repositories:

- [revit-mcp](https://github.com/mcp-servers-for-revit/revit-mcp) - MCP server
- [revit-mcp-plugin](https://github.com/mcp-servers-for-revit/revit-mcp-plugin) - Revit plugin
- [revit-mcp-commandset](https://github.com/mcp-servers-for-revit/revit-mcp-commandset) - Command set

Thank you to the original authors for creating the foundation that this project builds upon.

## License

[MIT](LICENSE)

## 作成者

本プロジェクトは [Hkeitoku](https://github.com/Hkeitoku) が開発しています。

Autodesk RevitとAIをMCPで接続し、建築設計・積算作業を効率化することを目的としています。
