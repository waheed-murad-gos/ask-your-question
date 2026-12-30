# Ask Your Question – GoS Knowledge Expert

*Find trusted answers from Government of Saskatchewan information.*

Ask Your Question is a question-and-answer web application for Government of Saskatchewan knowledge. It uses a single Azure AI Foundry agent. That agent answers only from a central knowledge base of documents that administrators upload. The site uses Government of Saskatchewan colours.

## Features

**For users** (no sign-in, at `/`):
- Optionally choose a category, then ask a question in plain language.
- Choosing a category limits the evidence to that category. Leaving it blank searches every category.
- Answers are grounded in the indexed documents and list their sources.
- If the knowledge base has nothing relevant, the app says so rather than guessing.

**For administrators** (sign in at `/admin`):
- **Categories** (`/admin`): create categories, and delete them with a confirmation prompt.
  - A category that still has documents can't be deleted.
- **Knowledge upload** (`/admin/upload`): upload a PDF (with selectable text), Word (.docx) or UTF-8 text document, up to 25 MB, into a category.
  - The admin must confirm the document is approved for use in the knowledge base.
  - The document is usually searchable within a few minutes.
- **Category documents** (`/admin/documents`): see each category's documents, with the uploader and upload time. Click a category heading to expand or collapse it.

## How it works

```mermaid
flowchart LR
  U[User / Admin browser<br/>React + Vite] --> API[ASP.NET Core .NET 10 API]
  API --> SQL[(SQL Server<br/>categories, documents, admin accounts)]
  API -- upload --> Blob[(Azure Blob Storage)]
  Blob -- indexer --> IQ[Foundry IQ<br/>Azure AI Search knowledge base]
  API -- retrieve passages --> IQ
  API -- question + evidence --> Agent[Azure AI Foundry agent]
```

1. An admin uploads a document. The API saves the file in a private Blob container, tagged with its category, and records it in SQL.
2. The API starts the Foundry IQ (Azure AI Search) indexer. The indexer chunks the document and indexes it into the knowledge base.
3. A user asks a question. The API retrieves the relevant passages from Foundry IQ, filtered by category if one was chosen. It then sends the question and only those passages to the Foundry agent.
4. The agent writes an answer that cites the passages. The API maps each citation back to its document title.

## Technology stack

| Layer | Technology |
|---|---|
| Frontend | React + TypeScript (Vite) in `client/` |
| Backend | ASP.NET Core minimal API (.NET 10), EF Core and ASP.NET Core Identity, in `server/` |
| Database | SQL Server or LocalDB, for categories, the document catalog and admin accounts |
| AI | Azure AI Foundry prompt agent (Responses API) |
| Knowledge | Foundry IQ knowledge base on Azure AI Search, with a Blob indexer |
| Storage | Azure Blob Storage |
| Tests | xUnit in `tests/` (`dotnet test tests`) |

## Project structure

```
client/           React frontend (App.tsx contains the pages; index.css the GoS theme)
server/           ASP.NET Core API
  Program.cs        Startup, authentication, Azure clients and endpoint mapping
  AdminEndpoints.cs Admin sign-in, categories (create/delete) and the document library
  Uploads.cs        Document upload, Blob storage and indexer trigger
  Answers.cs        Foundry IQ retrieval, Foundry agent call and settings validation
  KnowledgeDb.cs    EF Core model
  Migrations/       Database migrations
deploy/search.http  Azure AI Search setup requests (index, data source, indexer, knowledge source)
tests/            API tests
```

## Sign in to Azure first (required)

> [!IMPORTANT]
> For now, run `az login` before you start the API. In Development, the app reaches Azure AI Foundry, Foundry IQ and Blob Storage using your Azure CLI sign-in (`AzureCliCredential`). If you skip this, questions and uploads fail.

```powershell
az login --tenant <your-tenant-id>
az account show   # confirm the right account and tenant
```

- The signed-in account needs access to the Foundry project, the Search service and the storage account (see the roles below).
- If your token expires, run `az login` again and restart the API.
- In other environments, the app uses `DefaultAzureCredential` (for example, a managed identity on Azure App Service) instead of `az login`.

## Run locally

Use the latest serviced .NET 10 SDK/runtime, a Node.js release supported by Vite (22.12+), SQL Server or SQL Server LocalDB, and Azure CLI. On Windows PowerShell, use `npm.cmd` if script execution blocks `npm`.

1. Sign in to Azure with `az login` (see [Sign in to Azure first](#sign-in-to-azure-first-required)). Provision or configure the resources below before starting the API.
2. Set `ConnectionStrings:Knowledge` and the required Azure settings using `dotnet user-secrets set "<setting>" "<value>" --project server`. An example LocalDB connection using Windows authentication is `Server=(localdb)\MSSQLLocalDB;Database=GosKnowledge;Integrated Security=true;TrustServerCertificate=true` (local only).
3. In a development environment, install or update `dotnet-ef` for EF Core 10, apply migrations, and provision an administrator from an interactive terminal. Supply the password only when prompted.

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   dotnet tool install --global dotnet-ef --version 10.0.16
   dotnet ef database update --project server
   dotnet run --project server --no-launch-profile -- create-admin <username>
   dotnet run --project server --launch-profile http
   ```
4. In a second terminal run `npm --prefix client ci` and `npm --prefix client run dev`, then open `http://localhost:5173` or `/admin` for sign-in. The Vite proxy forwards API requests to port 5003. Use `dotnet publish server -c Release` to build a single deployable app that serves both the API and React frontend.

### Configuration

| Key | Value |
|---|---|
| `ConnectionStrings:Knowledge` | SQL Server/Azure SQL connection. Use a managed identity in production where possible. |
| `Azure:TenantId` | Optional Entra tenant that owns the Azure resources. In Development the app authenticates only with your `az login` session (sign in with `az login --tenant <id>`); other environments use `DefaultAzureCredential`. |
| `Storage:ServiceUri`, `Storage:Container` | Blob service URL and private container name. |
| `Storage:ConnectionString` | Optional server-only secret instead of managed identity for Blob Storage. |
| `FoundryIq:Endpoint`, `FoundryIq:KnowledgeBase`, `FoundryIq:KnowledgeSource` | Search service URL, dedicated public knowledge base, and its sole search-index source. |
| `FoundryIq:ApiKey` | Optional server-only Search query key instead of managed identity. |
| `FoundryIq:Indexer` | Optional indexer name (for example `gos-public-indexer`). When set, each upload starts that indexer so documents become searchable in about a minute instead of waiting for the schedule. Requires **Search Service Contributor** for the app identity. |
| `FoundryIq:RerankerThreshold` | Optional minimum semantic relevance score, from 0 to 4. Tune against representative questions before opening to the public. |
| `Foundry:ProjectEndpoint`, `Foundry:AgentName`, `Foundry:AgentVersion` | Current Foundry project URL (including `/api/projects/<project>`), existing prompt-agent name and pinned version. Uses Entra authentication; no Foundry key is needed. |

Keep values out of Git and out of the frontend. On Azure App Service use application settings (replace `:` with `__`), managed identity and Key Vault references for any secrets. Enforce HTTPS at the ingress and persist ASP.NET Core Data Protection keys across restarts/instances. For a public deployment, enforce per-client and service-wide limits at the gateway as well: the app's rate limits are per-process and use the direct peer IP, which can be a shared proxy address. Give the runtime SQL principal data access only; run migrations separately with an operator identity.

## Connect the existing Azure resources

1. Create a private Blob container dedicated to documents approved for public release. Enable native blob soft delete before indexing and set a retention window longer than the longest expected indexing interruption. Review storage/network settings so that both the app and Search indexer can reach it. Assign **Storage Blob Data Contributor** to the app identity and **Storage Blob Data Reader** to the Search service's system-assigned identity.
2. On the existing Foundry IQ service, enable semantic ranker and role-based access. Apply the index, Blob data source, skillset, indexer and knowledge source in [`deploy/search.http`](deploy/search.http). Define `searchEndpoint`, `storageResourceId` (full Azure Storage account resource ID), `container`, `knowledgeBase` and `searchToken` in your REST client's local configuration. Obtain the short-lived token via `az account get-access-token --scope https://search.azure.com/.default --query accessToken -o tsv`. Use a Search administration identity with **Search Service Contributor** for setup.
3. Attach `gos-public-source` as the **only** source of the app's public knowledge base. Reuse an existing empty or dedicated public knowledge base if appropriate. If the existing base is shared or private, leave it unchanged and create the dedicated base in the same service with the create-only request. Give the app identity **Search Index Data Reader** on the app's knowledge base and set the configuration keys above.
4. In the existing Foundry prompt agent, save a version for the app without web search, knowledge tools, memory or actions. Its instructions should require answering only from supplied evidence and citing the provided IDs (such as `[1]`), or returning `INSUFFICIENT_EVIDENCE`. Pin that version and grant the app identity **Foundry User** on the Foundry resource. The backend retrieves scoped evidence itself; do not attach an independent, unfiltered retrieval tool to this agent version.

### Verify the live pipeline

- Sign in as an admin, create two categories, and upload an approved UTF-8 test document containing a distinctive factual statement in one category. Immediately after upload the UI says the document is awaiting indexing.
- Check the indexer status and an indexed chunk for `document_id`, `category_id`, and `chunk`. The schedule is five minutes (about a minute when `FoundryIq:Indexer` is set), not a guarantee of availability. On failure check per-item errors, tier extraction limits, managed identity, and networking. PDFs need selectable text; OCR is not provided. Upload checks identify file formats and are not malware scanning; apply your organization's scanning and publication workflow before uploading.
- In a signed-out browser, ask for the distinctive fact with the matching category and then with no category; verify both answers cite the test filename. Select the other category and verify the fact is not available from the test document. Test an unanswerable question. Never upload sensitive material: categories are search filters, not permissions.
- If an upload fails between Blob Storage and SQL, the catalog record remains unconfirmed and is not eligible for answers. Operators should reconcile unconfirmed records and their generated blob names before retrying. To withdraw a document, first remove its eligibility in SQL (`Uploaded = 0` by document ID), then soft-delete its blob and verify index cleanup.
