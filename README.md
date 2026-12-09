# Nova Learning Management System

A full-stack learning management system for organizing courses, learning materials, activities, submissions, and role-based access for administrators, teachers, and students.

**Live demo:** [novalms-tiqk.onrender.com](https://novalms-tiqk.onrender.com/). Visitors can create a student account.

## Product capabilities

- **Administration:** manage users and roles, courses, modules, activity types, and course assignments.
- **Teaching:** organize course content, publish documents, set activities and deadlines, review student work, and provide feedback.
- **Learning:** view enrolled courses and study material, track activities, submit work, and receive notifications.
- **Security:** ASP.NET Core Identity for the Blazor Server sign-in, JWT authentication for API requests, role-based authorization, and a same-origin server proxy between the browser and API.

## Solution architecture

The solution is organized into these projects:

| Project | Responsibility |
| --- | --- |
| `LMS.Blazor/LMS.Blazor` | ASP.NET Core Blazor host, Identity, server-side API proxy, and notification WebSocket endpoint |
| `LMS.Blazor/LMS.Blazor.Client` | Interactive WebAssembly UI and browser-side client services |
| `LMS.API` | REST API, authentication, CORS, Swagger, database migrations, and sample-data startup service |
| `LMS.Presentation` | API controllers and HTTP contracts |
| `LMS.Services` | Application services and access-control logic |
| `LMS.Infractructure` | Entity Framework Core context, migrations, repositories, and file storage |
| `Domain.Models` | Domain entities and configuration models |
| `Domain.Contracts`, `Service.Contracts` | Repository, storage, and application-service interfaces |
| `LMS.Shared` | DTOs shared between the API and Blazor client |
| `LMS.Tests` | xUnit tests for the security rules (proxy paths, upload policy, paging) |

Browser API requests use the Blazor Server proxy (`/api/proxy/...`). The server forwards them to the API with a JWT; the browser does not call the API directly.

## Technology

- .NET 10 / C#
- Blazor Web App with Interactive WebAssembly
- ASP.NET Core Web API and Identity
- Entity Framework Core with SQL Server
- JWT bearer authentication
- Swagger / OpenAPI

## Prerequisites

- .NET 10 SDK
- Visual Studio 2026 or another .NET-compatible editor
- SQL Server LocalDB (included with Visual Studio workloads that support it)

## Run locally

### 1. Configure development secrets

The API reads its JWT signing key and the admin account password from User Secrets. From the repository root, set them with a strong local-only value:

```powershell
dotnet user-secrets set "JwtSettings:SecretKey" "<random secret of at least 32 bytes>" --project LMS.API/LMS.API.csproj
dotnet user-secrets set "SeedData:AdminPassword" "<development admin password>" --project LMS.API/LMS.API.csproj
```

Do not commit real passwords, signing keys, or database credentials. The Blazor Server and API Development settings both use the same LocalDB database:

```text
Server=(localdb)\mssqllocaldb;Database=LmsDB;Trusted_Connection=True;MultipleActiveResultSets=true
```

### 2. Start the API

```powershell
dotnet run --project LMS.API/LMS.API.csproj --launch-profile https
```

The API listens at `https://localhost:7213`. Pending Entity Framework migrations are applied at startup. In Development, the seeder creates the roles, the activity types and one admin account (`admin@nova.test`, password from `SeedData:AdminPassword`). Sign in as the admin to create teachers, students and courses. Swagger is available at `https://localhost:7213/swagger` (Development only).

### 3. Start the Blazor application

In another terminal:

```powershell
dotnet run --project LMS.Blazor/LMS.Blazor/LMS.Blazor.csproj --launch-profile https
```

The Blazor site listens at `https://localhost:7220`. Its Development configuration points to the local API at `https://localhost:7213/`.

Alternatively, open `LMS.sln` in Visual Studio and start the API and Blazor projects together. For local HTTP development, use the `http` launch profiles; production remains HTTPS-only.

## Configuration reference

Settings are layered by environment. Shared `appsettings.json` files contain non-secret defaults; `appsettings.Development.json` contains local-only settings; production secrets and connection strings should be injected by the deployment environment or secret store.

| Setting | API | Blazor Server | Purpose |
| --- | --- | --- | --- |
| Database connection | `ConnectionStrings:ApplicationDbContext` | `ConnectionStrings:DefaultConnection` | Both local settings use `LmsDB`. Production must point both applications at the same database. |
| API URL | N/A | `LmsApiBaseUrl` | API endpoint used by the server-side proxy. Set to the local API in Development and to the deployed API in Production. |
| CORS origins | `Cors:AllowedOrigins` | N/A | Production accepts only configured HTTPS frontend origins. Localhost is allowed only in Development. |
| JWT issuer/audience/key | `JwtSettings` | N/A | Issuer and audience are environment-specific; keep the signing key in User Secrets or a production secret store. |
| Admin account | `SeedData` | N/A | `AdminEmail` (default `admin@nova.test`) and `AdminPassword` for the single seeded admin. Outside Development the seed runs only when `Enabled` is true. |

Development values are in `LMS.API/appsettings.Development.json` and `LMS.Blazor/LMS.Blazor/appsettings.Development.json`. Production domain placeholders are intentionally empty in the Production settings; configure `AllowedHosts`, `Cors:AllowedOrigins`, API JWT issuer/audience, and connection strings only when a production host and database have been chosen. Use the `Cors__AllowedOrigins__0` environment variable for the first allowed HTTPS frontend origin. The app will fail clearly if required production settings are not supplied.

## Production setup

Before starting the API in Production, provide these settings through the hosting provider's secret/environment configuration:

- `ConnectionStrings__ApplicationDbContext`
- `JwtSettings__SecretKey` (cryptographically random, at least 32 bytes)
- `SeedData__AdminPassword`

The password must meet the Production policy: at least 12 characters, including uppercase, lowercase, a digit, and a symbol. On startup the seed creates the roles, the activity types and a single admin account (`SeedData__AdminEmail`, default `admin@nova.test`) if it does not exist yet; it never changes an existing account and creates no teachers, students or courses. Set `SeedData__Enabled=false` once the admin exists. Production requests use HTTPS, secure cookies, HSTS, and a CORS policy restricted to the configured Nova frontend origin.

Uploaded files are limited to 10 MB and to document, archive and image types (PDF, Office, text, Markdown, CSV, ZIP, PNG, JPEG, GIF, WebP). SVG, HTML and script files are rejected.

The Blazor Server host persists Data Protection keys in `LMS.Blazor/LMS.Blazor/App_Data/Keys`. Ensure the application identity can write to this directory. On Windows, the key ring is protected with DPAPI.

## Build and validate

Build the whole solution from the repository root:

```powershell
dotnet build LMS.sln
```

Run the tests:

```powershell
dotnet test LMS.Tests/LMS.Tests.csproj
```

`LMS.Tests` covers the security rules: which paths the API proxy may forward to, the upload type and size policy, and paging limits.

## Data model overview

The core learning structure is **Course → Module → Activity**. Teachers are assigned to courses, students enroll in courses, and activities may receive submissions. Courses, modules, and activities can have associated documents. Submissions can include uploaded files and teacher feedback comments.

## Credential hygiene

If a credential has ever been committed, rotate it even after removing it from the current settings files. Removing a value from the working tree does not remove it from Git history.

## Contributors

Nova LMS was built as a team project by Kalle Lindqvist (kalleloko), Felix Havlind, amjadnatouf, louai20, Dimitris Björlingh, Bullhoff and Leonid. This repository is a cleaned snapshot of that work; the original commit history is not included.

## License

Released under the [MIT License](LICENSE).
