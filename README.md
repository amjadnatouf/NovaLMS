# Nova Learning Management System

A full-stack learning management system for organizing courses, learning materials, activities, submissions, and role-based access for administrators, teachers, and students.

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

The API reads its JWT signing key and demo-account password from User Secrets. From the repository root, set them with a strong local-only value:

```powershell
dotnet user-secrets set "JwtSettings:SecretKey" "<random secret of at least 32 bytes>" --project LMS.API/LMS.API.csproj
dotnet user-secrets set "password" "<development seed password>" --project LMS.API/LMS.API.csproj
```

Do not commit real passwords, signing keys, or database credentials. The Blazor Server and API Development settings both use the same LocalDB database:

```text
Server=(localdb)\mssqllocaldb;Database=LmsDB;Trusted_Connection=True;MultipleActiveResultSets=true
```

### 2. Start the API

```powershell
dotnet run --project LMS.API/LMS.API.csproj --launch-profile https
```

The API listens at `https://localhost:7213`. Pending Entity Framework migrations are applied at startup. In Development, the hosted seeder creates demo roles, users, and course content when configured. Swagger is available at `https://localhost:7213/swagger`.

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
| Seed accounts | `SeedData` | N/A | Demo seed is opt-in and requires separate passwords for the admin, teacher, and student. |

Development values are in `LMS.API/appsettings.Development.json` and `LMS.Blazor/LMS.Blazor/appsettings.Development.json`. Production domain placeholders are intentionally empty in the Production settings; configure `AllowedHosts`, `Cors:AllowedOrigins`, API JWT issuer/audience, and connection strings only when a production host and database have been chosen. Use the `Cors__AllowedOrigins__0` environment variable for the first allowed HTTPS frontend origin. The app will fail clearly if required production settings are not supplied.

## Production sample data

The API Production configuration enables a guarded sample seed. Before starting the API in Production, provide these settings through the hosting provider's secret/environment configuration:

- `ConnectionStrings__ApplicationDbContext`
- `JwtSettings__SecretKey` (cryptographically random, at least 32 bytes)
- `SeedData__AdminPassword`
- `SeedData__TeacherPassword`
- `SeedData__StudentPassword`

Use three distinct passwords that meet the Production policy: at least 12 characters, including uppercase, lowercase, a digit, and a symbol. On an empty database, the seed creates one account for each role (`admin@nova.test`, `teacher@nova.test`, and `student@nova.test`), plus two sample courses, modules, activities, and downloadable documents. The configured emails are also the usernames.

Production seeding skips a database that already has users or courses, and never runs the Development legacy-data cleanup. Use only a dedicated demo database; do not use the generated accounts for real users. Set `SeedData__Enabled=false` after the seed completes. Production requests use HTTPS, secure cookies, HSTS, and a CORS policy restricted to the configured Nova frontend origin.

The Blazor Server host persists Data Protection keys in `LMS.Blazor/LMS.Blazor/App_Data/Keys`. Ensure the application identity can write to this directory. On Windows, the key ring is protected with DPAPI.

## Build and validate

Build the whole solution from the repository root:

```powershell
dotnet build LMS.sln
```

Individual projects can be built with the corresponding `dotnet build <project-file>` command. No test project is currently included in the solution; validate changes with a build and targeted manual checks.

## Data model overview

The core learning structure is **Course → Module → Activity**. Teachers are assigned to courses, students enroll in courses, and activities may receive submissions. Courses, modules, and activities can have associated documents. Submissions can include uploaded files and teacher feedback comments.

## Credential hygiene

If a credential has ever been committed, rotate it even after removing it from the current settings files. Removing a value from the working tree does not remove it from Git history.

## Contributors

Nova LMS was built as a team project by Kalle Lindqvist (kalleloko), Felix Havlind, amjadnatouf, louai20, Dimitris Björlingh, Bullhoff and Leonid. This repository is a cleaned snapshot of that work; the original commit history is not included.

## License

Released under the [MIT License](LICENSE).
