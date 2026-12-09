using System.Data;
using Domain.Models.Entities;
using LMS.Infractructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Text;

namespace LMS.API.Services;

/// <summary>
/// Seeds Development demo data and, when enabled, a minimal Production demo dataset on an empty database.
/// Legacy demo cleanup runs only in Development.
/// </summary>
public class DataSeedHostingService : IHostedService
{
    private readonly IServiceProvider serviceProvider;
    private readonly IConfiguration configuration;
    private readonly ILogger<DataSeedHostingService> logger;
    private UserManager<ApplicationUser> userManager = null!;
    private RoleManager<IdentityRole> roleManager = null!;
    private ApplicationDbContext dbContext = null!;
    private string uploadRoot = string.Empty;
    private string? seedPassword;

    private const string AdminRole = "Admin";
    private const string TeacherRole = "Teacher";
    private const string StudentRole = "Student";

    /// <summary>Only the old random seeder created this account; its presence means old demo data is still there.</summary>
    private const string LegacySeedMarkerEmail = "teacher1@test.com";

    // Accounts that must always be able to sign in without the email-confirmation step.
    private static readonly string[] AlwaysConfirmedEmails =
    [
        "admin@mail.com",
        "teacher@test.com",
        "tifo@mail.com"
    ];

    // Accounts kept when the old demo data is removed (besides every Admin).
    private static readonly string[] KeepAccountEmails =
    [
        .. AlwaysConfirmedEmails,
        "admin@test.com",
        "student@test.com"
    ];

    public DataSeedHostingService(IServiceProvider serviceProvider, IConfiguration configuration, ILogger<DataSeedHostingService> logger)
    {
        this.serviceProvider = serviceProvider;
        this.configuration = configuration;
        this.logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = serviceProvider.CreateScope();

        var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
        var isDevelopment = env.IsDevelopment();
        var productionSeedingEnabled = configuration.GetValue<bool>("SeedData:Enabled");
        if (!isDevelopment && !productionSeedingEnabled)
        {
            logger.LogInformation("Seed data is disabled outside Development. Set SeedData:Enabled=true to run the one-time production demo seed.");
            return;
        }

        // Same folder LocalFileStorage serves documents from (see FileStorageServiceExtensions).
        uploadRoot = Path.Combine(env.ContentRootPath, "AppData", "UploadedDocuments");

        dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

        try
        {
            if (!isDevelopment)
            {
                await SeedProductionDemoDataAsync(cancellationToken);
                return;
            }

            seedPassword = configuration["password"];
            if (string.IsNullOrWhiteSpace(seedPassword))
                throw new InvalidOperationException("Configure the development seed password with User Secrets key 'password'.");

            await AddRolesAsync([AdminRole, TeacherRole, StudentRole]);
            await RemoveLegacyDemoDataAsync(cancellationToken);

            if (!await dbContext.Courses.AnyAsync(cancellationToken))
                await SeedRealContentAsync(cancellationToken);

            await EnsureModuleMaterialAsync(cancellationToken);
            await EnsureDemoAdminAsync();
            await EnsureEmailsConfirmedAsync(AlwaysConfirmedEmails);

            logger.LogInformation("Development seed complete.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Data seed failed: {Message}", ex.Message);
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task SeedProductionDemoDataAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        if (await dbContext.Users.AnyAsync(cancellationToken) || await dbContext.Courses.AnyAsync(cancellationToken))
        {
            logger.LogInformation("Production demo seed skipped because the database already contains users or courses.");
            return;
        }

        var adminEmail = configuration["SeedData:AdminEmail"] ?? "admin@nova.test";
        var teacherEmail = configuration["SeedData:TeacherEmail"] ?? "teacher@nova.test";
        var studentEmail = configuration["SeedData:StudentEmail"] ?? "student@nova.test";
        var adminPassword = configuration["SeedData:AdminPassword"];
        var teacherPassword = configuration["SeedData:TeacherPassword"];
        var studentPassword = configuration["SeedData:StudentPassword"];

        if (string.IsNullOrWhiteSpace(adminPassword) ||
            string.IsNullOrWhiteSpace(teacherPassword) ||
            string.IsNullOrWhiteSpace(studentPassword))
        {
            throw new InvalidOperationException("Production seeding requires SeedData:AdminPassword, SeedData:TeacherPassword, and SeedData:StudentPassword to be configured as deployment secrets.");
        }

        if (new[] { adminPassword, teacherPassword, studentPassword }.Distinct(StringComparer.Ordinal).Count() != 3)
            throw new InvalidOperationException("Production seed account passwords must be different from each other.");

        if (new[] { adminEmail, teacherEmail, studentEmail }.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
            throw new InvalidOperationException("Production seed account email addresses must be different from each other.");

        var createdFiles = new List<string>();
        try
        {
            await AddRolesAsync([AdminRole, TeacherRole, StudentRole]);

            var admin = await EnsureUserAsync(new SeedPerson(adminEmail, adminEmail), AdminRole, adminPassword);
            var teacher = await EnsureUserAsync(new SeedPerson(teacherEmail, teacherEmail), TeacherRole, teacherPassword);
            var student = await EnsureUserAsync(new SeedPerson(studentEmail, studentEmail), StudentRole, studentPassword);
            var activityTypes = await SeedActivityTypesAsync();
            var typeByName = activityTypes.ToDictionary(type => type.Name, StringComparer.OrdinalIgnoreCase);

            Directory.CreateDirectory(uploadRoot);
            await SeedProductionCourseAsync("Nova Foundations", teacher, student, typeByName, createdFiles, cancellationToken);
            await SeedProductionCourseAsync("Nova Web Development", teacher, student, typeByName, createdFiles, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            logger.LogInformation("Seeded production demo accounts and two sample courses. Admin: {AdminEmail}; teacher: {TeacherEmail}; student: {StudentEmail}.", admin.Email, teacher.Email, student.Email);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            foreach (var file in createdFiles)
            {
                if (File.Exists(file))
                    File.Delete(file);
            }

            throw;
        }
    }

    private async Task SeedProductionCourseAsync(
        string name,
        ApplicationUser teacher,
        ApplicationUser student,
        IReadOnlyDictionary<string, ActivityType> activityTypes,
        ICollection<string> createdFiles,
        CancellationToken cancellationToken)
    {
        var startDate = DateTime.UtcNow.Date.AddDays(1);
        var course = new Course
        {
            Name = name,
            Description = $"Production demo course for testing {name} features.",
            StartDate = startDate,
            CourseTeachers = [new CourseTeacher { TeacherId = teacher.Id }],
            CourseStudents = [new CourseStudent { StudentId = student.Id }]
        };
        dbContext.Courses.Add(course);
        await dbContext.SaveChangesAsync(cancellationToken);

        student.CourseId ??= course.Id;
        var module = new Module
        {
            CourseId = course.Id,
            Name = $"{name} - Getting Started",
            Description = "An introductory module with sample learning material and activities.",
            StartDate = startDate,
            EndDate = startDate.AddDays(13).AddHours(17),
            Content = $"# {name}\n\nRead the module notes, attend the introduction, and complete the attached assignment."
        };
        dbContext.Modules.Add(module);
        await dbContext.SaveChangesAsync(cancellationToken);

        var lecture = new Activity
        {
            ModuleId = module.Id,
            Name = "Course introduction",
            Description = "Review the course goals and discuss the learning plan.",
            ActivityTypeId = activityTypes["Lecture"].Id,
            StartTime = startDate.AddHours(9),
            EndTime = startDate.AddHours(10)
        };
        var assignment = new Activity
        {
            ModuleId = module.Id,
            Name = "Getting started assignment",
            Description = "Complete the introductory task and submit your work for feedback.",
            ActivityTypeId = activityTypes["Assignment"].Id,
            StartTime = startDate.AddDays(1).AddHours(9),
            EndTime = startDate.AddDays(7).AddHours(23).AddMinutes(59)
        };
        dbContext.Activities.AddRange(lecture, assignment);
        await dbContext.SaveChangesAsync(cancellationToken);

        createdFiles.Add(AddMarkdownDocument(teacher, $"{name} syllabus", "Sample course overview and assessment details.",
            $"# {name}\n\n{course.Description}\n\n## Assessment\nComplete the module assignment and review the attached study notes.", courseId: course.Id));
        createdFiles.Add(AddMarkdownDocument(teacher, $"{module.Name} notes", "Sample module study material.",
            $"# {module.Name}\n\nRead the course overview, attend the introduction, and complete the assignment.", moduleId: module.Id));
        createdFiles.Add(AddMarkdownDocument(teacher, "Getting started assignment brief", "Sample assignment instructions.",
            $"# Getting started assignment\n\n{assignment.Description}\n\nDue: {assignment.EndTime:yyyy-MM-dd HH:mm} UTC.", activityId: assignment.Id));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    // =====================================================================================
    //  Cleanup of the old random demo data (runs once)
    // =====================================================================================

    private async Task RemoveLegacyDemoDataAsync(CancellationToken ct)
    {
        if (await userManager.FindByEmailAsync(LegacySeedMarkerEmail) is null)
            return;

        logger.LogWarning("Old random demo data found – removing all courses/content and the generated demo users before reseeding.");

        // Delete the stored files of every document first.
        var storedFiles = await dbContext.Documents.Select(d => d.StoredFileName).ToListAsync(ct);
        foreach (var file in storedFiles.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            var path = Path.Combine(uploadRoot, file);
            if (File.Exists(path)) File.Delete(path);
        }

        // Content, child tables first (several FKs are Restrict/NoAction).
        await dbContext.Set<SubmissionComment>().ExecuteDeleteAsync(ct);
        await dbContext.Documents.ExecuteDeleteAsync(ct);
        await dbContext.Submissions.ExecuteDeleteAsync(ct);
        await dbContext.Activities.ExecuteDeleteAsync(ct);
        await dbContext.Modules.ExecuteDeleteAsync(ct);
        await dbContext.CourseStudents.ExecuteDeleteAsync(ct);
        await dbContext.CourseTeachers.ExecuteDeleteAsync(ct);
        await dbContext.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.CourseId, (int?)null), ct);
        await dbContext.Courses.ExecuteDeleteAsync(ct);

        // Generated users: everyone except admins and the accounts people actually sign in with.
        var keep = KeepAccountEmails.Select(e => e.ToUpperInvariant()).ToHashSet();
        var adminIds = (await userManager.GetUsersInRoleAsync(AdminRole)).Select(u => u.Id).ToHashSet();

        var toDelete = await dbContext.Users
            .Where(u => u.NormalizedEmail == null || !keep.Contains(u.NormalizedEmail))
            .ToListAsync(ct);

        foreach (var user in toDelete.Where(u => !adminIds.Contains(u.Id)))
        {
            var result = await userManager.DeleteAsync(user);
            if (!result.Succeeded)
                logger.LogWarning("Could not delete demo user {Email}: {Errors}", user.Email,
                    string.Join(", ", result.Errors.Select(e => e.Description)));
        }

        logger.LogInformation("Old demo data removed.");
    }

    // =====================================================================================
    //  Real content
    // =====================================================================================

    private sealed record SeedActivity(string Type, string Name, string Description, int Day, int StartHour, int EndHour, int DueInDays = 0);
    private sealed record SeedModule(string Name, string Description, int LengthDays, SeedActivity[] Activities);
    private sealed record SeedCourse(string Name, string Description, int StartOffsetDays, string[] Teachers, SeedModule[] Modules);
    private sealed record SeedPerson(string UserName, string Email);

    private static readonly SeedPerson[] TeacherAccounts =
    [
        new("teacher@test.com", "teacher@test.com"),
        new("erik.johansson", "erik.johansson@lms.test"),
        new("sara.nilsson", "sara.nilsson@lms.test")
    ];

    private static readonly SeedPerson[] StudentAccounts =
    [
        new("student@test.com", "student@test.com"),
        new("amira.hassan", "amira.hassan@lms.test"),
        new("johan.berg", "johan.berg@lms.test"),
        new("lina.karlsson", "lina.karlsson@lms.test"),
        new("oskar.lund", "oskar.lund@lms.test"),
        new("maja.ek", "maja.ek@lms.test"),
        new("ali.rahimi", "ali.rahimi@lms.test"),
        new("elin.strand", "elin.strand@lms.test"),
        new("viktor.holm", "viktor.holm@lms.test"),
        new("nora.sandberg", "nora.sandberg@lms.test"),
        new("adam.wikstrom", "adam.wikstrom@lms.test"),
        new("sofia.alm", "sofia.alm@lms.test"),
        new("leo.nyberg", "leo.nyberg@lms.test")
    ];

    // Course name -> enrolled students (by email). Students may be in several courses.
    private static readonly Dictionary<string, string[]> Enrollments = new()
    {
        [".NET Fullstack Developer"] =
            ["student@test.com", "amira.hassan@lms.test", "johan.berg@lms.test", "lina.karlsson@lms.test",
             "oskar.lund@lms.test", "maja.ek@lms.test", "ali.rahimi@lms.test"],
        ["Frontend Development with React"] =
            ["student@test.com", "elin.strand@lms.test", "viktor.holm@lms.test", "amira.hassan@lms.test", "nora.sandberg@lms.test"],
        ["Cloud & DevOps with Azure"] =
            ["johan.berg@lms.test", "adam.wikstrom@lms.test", "sofia.alm@lms.test"],
        ["Data Analysis with Python"] =
            ["lina.karlsson@lms.test", "leo.nyberg@lms.test", "nora.sandberg@lms.test", "maja.ek@lms.test"]
    };

    private static readonly SeedCourse[] Courses =
    [
        new(".NET Fullstack Developer",
            "A 12-week full-time program that takes you from C# fundamentals to building and deploying a complete web application with ASP.NET Core, Entity Framework Core and Blazor. You work in teams on a real Learning Management System as your final project.",
            -42, ["teacher@test.com", "erik.johansson@lms.test"],
            [
                new("C# Fundamentals",
                    "Get comfortable with the .NET toolchain and the C# language: types, control flow, methods and object-oriented programming.\nBy the end of the module you can design and build a small console application with classes and interfaces.",
                    14,
                    [
                        new("Lecture", "Welcome & the .NET toolchain", "Course introduction, how the program works and what you will build.\n• Installing the .NET SDK and Visual Studio / VS Code\n• dotnet new, build, run\n• Solutions, projects and NuGet packages", 0, 9, 12),
                        new("Lecture", "Types, variables and control flow", "Value vs reference types, string handling, if/switch, loops and methods.\nWe finish with debugging techniques: breakpoints, watch windows and the call stack.", 1, 9, 12),
                        new("Exercise", "Console calculator", "Build a console calculator that supports +, −, ×, ÷ and handles invalid input without crashing.\nStretch goal: keep a history of calculations and let the user repeat one.", 2, 13, 16),
                        new("E-Learning", "Microsoft Learn: Take your first steps with C#", "Self-paced path on Microsoft Learn. Complete the modules on variables, branching and loops and bring questions to Thursday's lecture.", 3, 9, 16),
                        new("Lecture", "Object-oriented programming in C#", "Classes, objects, encapsulation, inheritance, interfaces and polymorphism – with plenty of live coding.", 7, 9, 12),
                        new("Exercise", "Model a library system", "Design classes for Book, Member and Loan. Implement borrowing and returning with rules for maximum loans and overdue books.", 8, 13, 16),
                        new("Assignment", "Garage management console app", "Build a console application that manages a garage with a fixed number of parking spots.\nRequirements:\n• Park and remove vehicles (car, bus, motorcycle, boat, airplane)\n• Search vehicles by registration number or properties\n• Use a generic collection class Garage<T> and an interface for the UI\n• Unit tests for the garage logic\nSubmit a link to your Git repository and a short README.", 9, 9, 23, 4)
                    ]),
                new("Collections, LINQ & Async",
                    "Work with data the .NET way: generic collections, LINQ queries and asynchronous programming with async/await.",
                    14,
                    [
                        new("Lecture", "Generic collections", "List<T>, Dictionary<TKey,TValue>, HashSet<T>, Queue and Stack – when to use which, and their performance characteristics.", 0, 9, 12),
                        new("Lecture", "LINQ in depth", "Query vs method syntax, deferred execution, projections, grouping and joins.", 1, 9, 12),
                        new("Exercise", "LINQ kata", "Solve 20 small LINQ challenges on an employee/department dataset. Try to write each answer as a single query.", 2, 13, 16),
                        new("Lecture", "async/await and Tasks", "Why asynchronous code matters, Task and Task<T>, cancellation tokens and common pitfalls like async void.", 7, 9, 12),
                        new("Assignment", "Weather data analyzer", "Read a CSV file with one year of weather observations and produce a report.\nRequirements:\n• Parse the file asynchronously\n• Use LINQ to find warmest/coldest days, monthly averages and the first day of meteorological autumn\n• Present the results in a clean console menu\nSubmit your repository link.", 8, 9, 23, 5)
                    ]),
                new("ASP.NET Core Web API & EF Core",
                    "Design and build RESTful APIs with ASP.NET Core, persist data with Entity Framework Core and secure endpoints with JWT authentication.",
                    21,
                    [
                        new("Lecture", "REST and ASP.NET Core", "HTTP verbs and status codes, controllers vs minimal APIs, routing, model binding and validation.", 0, 9, 12),
                        new("Lecture", "EF Core: code-first and migrations", "DbContext, entities and relationships, migrations, seeding data and loading related data.", 1, 9, 12),
                        new("Exercise", "Build a Todo API", "Create a Todo API with full CRUD, EF Core and SQL Server LocalDB. Document it with Swagger.", 2, 13, 16),
                        new("Lecture", "Authentication with JWT", "ASP.NET Core Identity, issuing JWT access and refresh tokens, and protecting endpoints with roles.", 8, 9, 12),
                        new("Other", "Code review session", "Teams present their API design and get feedback from the teachers and another team.", 13, 13, 16),
                        new("Assignment", "LMS API – milestone 1", "Group project, milestone 1: the LMS back end.\nRequirements:\n• Entities for courses, modules, activities and documents\n• RESTful endpoints with DTOs and validation\n• JWT authentication with Teacher and Student roles\n• Swagger documentation\nSubmit the repository link and a short description of who did what.", 14, 9, 23, 5)
                    ]),
                new("Blazor & Fullstack Project",
                    "Build interactive web UIs with Blazor and complete the LMS group project as a full-stack application.",
                    14,
                    [
                        new("Lecture", "Blazor components", "Component model, parameters, event callbacks, render modes and calling the API from Blazor WebAssembly.", 0, 9, 12),
                        new("Exercise", "Build a component library", "Create reusable components (card, modal, data table) and use them in a small demo app.", 1, 13, 16),
                        new("Assignment", "Final project: Learning Management System", "Deliver the complete LMS: Blazor front end connected to your API.\nRequirements:\n• Teachers manage courses, modules, activities and documents\n• Students see their course, upload submissions and receive feedback\n• Responsive, accessible UI\nSubmit the repository link and the presentation slides.", 2, 9, 23, 10),
                        new("Other", "Final presentations", "Each team demos the LMS (15 minutes) followed by questions.", 12, 9, 15)
                    ])
            ]),

        new("Frontend Development with React",
            "Learn to build modern, responsive single-page applications with JavaScript, React and TypeScript, including routing, state management and working with REST APIs.",
            -21, ["teacher@test.com", "sara.nilsson@lms.test"],
            [
                new("Modern JavaScript",
                    "The JavaScript you need before React: ES modules, arrow functions, destructuring, promises, fetch and async/await.",
                    14,
                    [
                        new("Lecture", "ES2015+ essentials", "let/const, arrow functions, template literals, destructuring, spread and modules.", 0, 9, 12),
                        new("Exercise", "DOM to-do list", "Build a to-do list with plain JavaScript that stores items in localStorage.", 1, 13, 16),
                        new("Lecture", "Promises, fetch and async/await", "Working with asynchronous code and calling REST APIs from the browser.", 7, 9, 12),
                        new("Assignment", "Country explorer", "Build a page that fetches countries from a public REST API and lets the user search and filter by region.\nRequirements:\n• async/await with error handling\n• Responsive layout with CSS grid\n• No frameworks\nSubmit a link to the deployed page and the repository.", 8, 9, 23, 4)
                    ]),
                new("React Fundamentals",
                    "Components, props, state and hooks – the building blocks of every React application.",
                    14,
                    [
                        new("Lecture", "Thinking in React", "Breaking a UI into components, props vs state and one-way data flow.", 0, 9, 12),
                        new("Lecture", "Hooks: useState and useEffect", "Managing local state and side effects, dependency arrays and cleanup.", 1, 9, 12),
                        new("Exercise", "Quiz app", "Build a multiple-choice quiz app with a score screen using useState.", 2, 13, 16),
                        new("E-Learning", "react.dev: Learn React tutorial", "Work through the official tic-tac-toe tutorial on react.dev at your own pace.", 3, 9, 16),
                        new("Assignment", "Recipe book SPA", "Build a recipe book where users can browse, search and add recipes.\nRequirements:\n• At least five reusable components\n• Controlled forms with validation\n• Data persisted in localStorage\nSubmit your repository link.", 7, 9, 23, 7)
                    ]),
                new("State, Routing & APIs",
                    "Scale your apps with React Router, context, custom hooks and TypeScript.",
                    14,
                    [
                        new("Lecture", "React Router", "Client-side routing, nested routes, route parameters and protected routes.", 0, 9, 12),
                        new("Lecture", "Context and custom hooks", "Sharing state without prop drilling and extracting reusable logic.", 1, 9, 12),
                        new("Assignment", "Movie watchlist with TypeScript", "Build a typed React app that searches a movie API, shows details pages and keeps a watchlist.\nSubmit the repository link and a deployed version.", 7, 9, 23, 6)
                    ])
            ]),

        new("Cloud & DevOps with Azure",
            "Automate the path from commit to production: Git workflows, CI/CD with GitHub Actions, containers with Docker and hosting on Microsoft Azure.",
            14, ["erik.johansson@lms.test"],
            [
                new("Git & CI/CD with GitHub Actions",
                    "Branching strategies, pull requests and automated build-and-test pipelines.",
                    10,
                    [
                        new("Lecture", "Git branching and pull requests", "Feature branches, rebasing vs merging, code review etiquette.", 0, 9, 12),
                        new("Exercise", "Your first workflow", "Create a GitHub Actions workflow that builds and tests a .NET project on every pull request.", 1, 13, 16),
                        new("Assignment", "CI pipeline for an existing project", "Add a complete CI pipeline (build, test, code coverage report) to one of your earlier projects. Submit the repository link.", 2, 9, 23, 5)
                    ]),
                new("Containers with Docker",
                    "Package applications as containers and run multi-container systems locally.",
                    10,
                    [
                        new("Lecture", "Docker fundamentals", "Images, containers, Dockerfiles, layers and registries.", 0, 9, 12),
                        new("Exercise", "Containerize an ASP.NET Core API", "Write a multi-stage Dockerfile and run the API together with SQL Server using docker compose.", 1, 13, 16)
                    ]),
                new("Deploying to Azure",
                    "Host web apps and databases on Azure and deploy them automatically.",
                    10,
                    [
                        new("Lecture", "Azure App Service and Azure SQL", "Resource groups, App Service plans, connection strings and managed identities.", 0, 9, 12),
                        new("Assignment", "Continuous deployment to Azure", "Extend your pipeline so the main branch is deployed to Azure App Service automatically. Submit the URL and repository link.", 2, 9, 23, 6)
                    ])
            ]),

        new("Data Analysis with Python",
            "Use Python, pandas and visualization libraries to clean, analyze and present real-world data sets.",
            -70, ["sara.nilsson@lms.test"],
            [
                new("Python Basics",
                    "Python syntax, data structures, functions and working in Jupyter notebooks.",
                    21,
                    [
                        new("Lecture", "Python for programmers", "Syntax, lists, dictionaries, comprehensions and functions.", 0, 9, 12),
                        new("Exercise", "Text statistics", "Count words, find the most common words and average sentence length in a book from Project Gutenberg.", 1, 13, 16),
                        new("Assignment", "Grade calculator notebook", "Write a Jupyter notebook that reads student grades from a CSV file and computes per-student and per-course statistics. Submit the notebook.", 7, 9, 23, 5)
                    ]),
                new("Data Wrangling with pandas",
                    "Load, clean, reshape and aggregate tabular data with pandas.",
                    21,
                    [
                        new("Lecture", "pandas DataFrames", "Reading CSV/Excel, selecting, filtering and handling missing values.", 0, 9, 12),
                        new("Lecture", "Grouping and merging", "groupby, pivot tables and joining data sets.", 2, 9, 12),
                        new("Assignment", "Clean the housing data set", "Clean a messy housing data set (missing values, wrong types, duplicates) and document every step. Submit the notebook.", 7, 9, 23, 7)
                    ]),
                new("Visualization & Final Report",
                    "Tell a story with data using matplotlib and seaborn, and present your findings.",
                    35,
                    [
                        new("Lecture", "Visualizing data", "Choosing the right chart, matplotlib and seaborn basics, labelling and colour.", 0, 9, 12),
                        new("Exercise", "Recreate a chart", "Recreate a published chart from a news article using the original data.", 1, 13, 16),
                        new("Assignment", "Final data analysis report", "Choose an open data set, ask three questions and answer them with analysis and visualizations. Submit the notebook and a two-page PDF summary.", 21, 9, 23, 12)
                    ])
            ])
    ];

    // Study material shown on each module page (between the description and the activities).
    // Format understood by the client: "## " heading, "- " bullet, blank line = new paragraph, URLs become links.
    private static readonly Dictionary<string, string> ModuleMaterial = new(StringComparer.OrdinalIgnoreCase)
    {
        ["C# Fundamentals"] = """
            ## Learning objectives
            - Set up the .NET SDK and create, build and run console projects from the CLI
            - Use value and reference types, strings, branching, loops and methods
            - Model a problem with classes, interfaces and inheritance
            - Debug with breakpoints, the watch window and the call stack

            ## Key concepts
            C# is a statically typed language: every variable has a type the compiler checks. Value types (int, double, bool, struct) hold their data directly; reference types (class, string, arrays) hold a reference to an object on the heap. Understanding the difference explains most "why did my variable change?" bugs.

            Object-oriented design is about putting data and the behaviour that works on that data in the same place. Prefer small classes with one clear responsibility, and depend on interfaces rather than concrete classes so parts can be swapped and tested.

            ## Reading
            - C# language tour: https://learn.microsoft.com/dotnet/csharp/tour-of-csharp/
            - Object-oriented programming in C#: https://learn.microsoft.com/dotnet/csharp/fundamentals/tutorials/oop
            - Debugging in Visual Studio: https://learn.microsoft.com/visualstudio/debugger/debugger-feature-tour

            ## Before the module ends
            - Finish the console calculator and the library exercise
            - Hand in the garage assignment with unit tests
            """,
        ["Collections, LINQ & Async"] = """
            ## Learning objectives
            - Choose the right generic collection for a problem
            - Write LINQ queries that filter, project, group and join data
            - Explain deferred execution and when a query actually runs
            - Write asynchronous code with async/await and cancellation

            ## Key concepts
            LINQ queries are lazy: building a query does nothing until you enumerate it (foreach, ToList, Count). Enumerating twice runs the query twice, so materialise with ToList() when you need the result more than once.

            async/await lets a thread do other work while waiting for I/O. Always return Task (never async void except for event handlers), pass CancellationToken through, and avoid .Result or .Wait(), which can deadlock.

            ## Reading
            - Collections overview: https://learn.microsoft.com/dotnet/standard/collections/
            - LINQ overview: https://learn.microsoft.com/dotnet/csharp/linq/
            - Asynchronous programming with async/await: https://learn.microsoft.com/dotnet/csharp/asynchronous-programming/
            """,
        ["ASP.NET Core Web API & EF Core"] = """
            ## Learning objectives
            - Design RESTful endpoints with correct verbs and status codes
            - Map entities to DTOs and validate input
            - Model relationships in EF Core and evolve the schema with migrations
            - Secure an API with JWT access and refresh tokens

            ## Key concepts
            A REST API exposes resources (courses, modules) as URLs and uses HTTP verbs for actions: GET reads, POST creates, PUT replaces, PATCH changes part of a resource, DELETE removes. Return 201 Created with a location for new resources, 404 when something does not exist and 403 when the user is signed in but not allowed.

            Never expose entities directly: DTOs decouple the API contract from the database model and stop over-posting. EF Core tracks the entities it loads, so updating a tracked entity and calling SaveChanges is all you need.

            ## Reading
            - Create a web API with ASP.NET Core: https://learn.microsoft.com/aspnet/core/tutorials/first-web-api
            - EF Core relationships: https://learn.microsoft.com/ef/core/modeling/relationships
            - EF Core migrations: https://learn.microsoft.com/ef/core/managing-schemas/migrations/
            - JWT bearer authentication: https://learn.microsoft.com/aspnet/core/security/authentication/configure-jwt-bearer-authentication
            """,
        ["Blazor & Fullstack Project"] = """
            ## Learning objectives
            - Build reusable Blazor components with parameters and callbacks
            - Choose a render mode and call a protected API from WebAssembly
            - Plan, build and present a full-stack application as a team

            ## Key concepts
            A Blazor component re-renders when its parameters change or an event handler finishes. Keep state in the component that owns it, pass data down with parameters and send changes up with EventCallback. Two-way binding (@bind-Value) is just a parameter plus a matching ValueChanged callback.

            ## Project workflow
            - Work in short iterations with a shared board (To do / Doing / Done)
            - One feature per branch, merged through a reviewed pull request
            - Demo the working product every Friday

            ## Reading
            - Blazor components: https://learn.microsoft.com/aspnet/core/blazor/components/
            - Render modes: https://learn.microsoft.com/aspnet/core/blazor/components/render-modes
            - Call a web API from Blazor: https://learn.microsoft.com/aspnet/core/blazor/call-web-api
            """,
        ["Modern JavaScript"] = """
            ## Learning objectives
            - Use modern syntax: let/const, arrow functions, destructuring, spread and modules
            - Manipulate the DOM and handle events without a framework
            - Call REST APIs with fetch and async/await, including error handling

            ## Key concepts
            JavaScript runs on a single thread with an event loop. Anything slow (network, timers) is asynchronous: fetch returns a Promise, and await pauses only the current async function, not the page. Always check response.ok: fetch only rejects on network failure, not on 404 or 500.

            ## Reading
            - MDN JavaScript guide: https://developer.mozilla.org/docs/Web/JavaScript/Guide
            - Using fetch: https://developer.mozilla.org/docs/Web/API/Fetch_API/Using_Fetch
            - javascript.info: https://javascript.info/
            """,
        ["React Fundamentals"] = """
            ## Learning objectives
            - Break a design into a tree of components
            - Use props, state and one-way data flow correctly
            - Manage side effects with useEffect and build controlled forms

            ## Key concepts
            In React the UI is a function of state. Never change state directly; call the setter so React re-renders. Keep state as close as possible to where it is used, and lift it up to the nearest common parent when two components need it.

            useEffect is for synchronising with something outside React (network, timers, localStorage). If you can calculate a value from props or state during render, you do not need an effect.

            ## Reading
            - Thinking in React: https://react.dev/learn/thinking-in-react
            - Managing state: https://react.dev/learn/managing-state
            - You might not need an effect: https://react.dev/learn/you-might-not-need-an-effect
            """,
        ["State, Routing & APIs"] = """
            ## Learning objectives
            - Add client-side routing with nested and protected routes
            - Share state with context and extract logic into custom hooks
            - Type props, state and API responses with TypeScript

            ## Key concepts
            Context removes prop drilling but re-renders every consumer when its value changes, so keep context values small and stable. Custom hooks (functions starting with "use") are the way to reuse stateful logic between components.

            ## Reading
            - React Router tutorial: https://reactrouter.com/
            - Passing data deeply with context: https://react.dev/learn/passing-data-deeply-with-context
            - TypeScript handbook: https://www.typescriptlang.org/docs/handbook/intro.html
            """,
        ["Git & CI/CD with GitHub Actions"] = """
            ## Learning objectives
            - Work with feature branches and pull requests
            - Write GitHub Actions workflows that build and test on every push
            - Read pipeline logs and fix failing builds

            ## Key concepts
            Continuous integration means every change is built and tested automatically before it is merged. A workflow is a YAML file in .github/workflows with triggers (on: push, pull_request), jobs and steps. Keep pipelines fast and fail early: restore, build, then test.

            ## Reading
            - Pro Git (free book), chapters 2-3: https://git-scm.com/book/en/v2
            - GitHub Actions quickstart: https://docs.github.com/actions/quickstart
            - Building and testing .NET: https://docs.github.com/actions/use-cases-and-examples/building-and-testing/building-and-testing-net
            """,
        ["Containers with Docker"] = """
            ## Learning objectives
            - Explain images, containers, layers and registries
            - Write a multi-stage Dockerfile for a .NET application
            - Run an API and its database together with Docker Compose

            ## Key concepts
            An image is a read-only template; a container is a running instance of it. Order Dockerfile instructions from least to most frequently changing so layers are cached, and use a multi-stage build so the final image contains only the runtime, not the SDK.

            ## Reading
            - Docker get started: https://docs.docker.com/get-started/
            - Containerize a .NET app: https://learn.microsoft.com/dotnet/core/docker/build-container
            - Docker Compose overview: https://docs.docker.com/compose/
            """,
        ["Deploying to Azure"] = """
            ## Learning objectives
            - Create App Service and Azure SQL resources in a resource group
            - Manage configuration and secrets without committing them
            - Deploy automatically from the main branch

            ## Key concepts
            Configuration differs per environment, so connection strings and keys belong in App Service settings or Key Vault, never in the repository. Prefer managed identities over passwords when one Azure service talks to another.

            ## Reading
            - Deploy an ASP.NET Core app to App Service: https://learn.microsoft.com/azure/app-service/quickstart-dotnetcore
            - Connect to Azure SQL with managed identity: https://learn.microsoft.com/azure/app-service/tutorial-connect-msi-sql-database
            - Deploy with GitHub Actions: https://learn.microsoft.com/azure/app-service/deploy-github-actions
            """,
        ["Python Basics"] = """
            ## Learning objectives
            - Write Python with lists, dictionaries, comprehensions and functions
            - Work effectively in Jupyter notebooks
            - Read and write CSV files

            ## Key concepts
            Python favours readable code: indentation is syntax, and list/dict comprehensions replace most simple loops. In notebooks, cells can run in any order, so restart the kernel and "Run all" before handing in to make sure the notebook works from top to bottom.

            ## Reading
            - The Python tutorial: https://docs.python.org/3/tutorial/
            - Jupyter notebook basics: https://jupyter-notebook.readthedocs.io/
            - csv module: https://docs.python.org/3/library/csv.html
            """,
        ["Data Wrangling with pandas"] = """
            ## Learning objectives
            - Load CSV and Excel data into DataFrames
            - Find and fix missing values, wrong types and duplicates
            - Aggregate with groupby and pivot tables, and combine data sets with merge

            ## Key concepts
            Most analysis time is spent cleaning data. Look before you change anything: df.info(), df.describe() and df.isna().sum() show types, ranges and gaps. Keep the raw data untouched and write every cleaning step in code so it can be repeated.

            ## Reading
            - 10 minutes to pandas: https://pandas.pydata.org/docs/user_guide/10min.html
            - Working with missing data: https://pandas.pydata.org/docs/user_guide/missing_data.html
            - Group by: split-apply-combine: https://pandas.pydata.org/docs/user_guide/groupby.html
            """,
        ["Visualization & Final Report"] = """
            ## Learning objectives
            - Choose a chart that answers a specific question
            - Build clear, labelled charts with matplotlib and seaborn
            - Present findings as a short, evidence-based report

            ## Key concepts
            Start from the question, not the chart type: comparison calls for bars, change over time for lines, relationships for scatter plots. Every chart needs a title that states the finding, labelled axes with units, and as little decoration as possible.

            ## Reading
            - matplotlib quick start: https://matplotlib.org/stable/users/explain/quick_start.html
            - seaborn tutorial: https://seaborn.pydata.org/tutorial.html
            - Fundamentals of Data Visualization (free book): https://clauswilke.com/dataviz/
            """
    };

    /// <summary>Fills in study material for seeded modules that do not have any yet (existing databases).</summary>
    private async Task EnsureModuleMaterialAsync(CancellationToken ct)
    {
        var names = ModuleMaterial.Keys.ToList();
        var modules = await dbContext.Modules
            .Where(m => m.Content == null && names.Contains(m.Name))
            .ToListAsync(ct);

        foreach (var module in modules)
            module.Content = ModuleMaterial[module.Name];

        if (modules.Count > 0)
            await dbContext.SaveChangesAsync(ct);
    }

    private async Task SeedRealContentAsync(CancellationToken ct)
    {
        var activityTypes = await SeedActivityTypesAsync();
        var typeByName = activityTypes.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

        var teachers = new Dictionary<string, ApplicationUser>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in TeacherAccounts)
            teachers[p.Email] = await EnsureUserAsync(p, TeacherRole);

        var students = new Dictionary<string, ApplicationUser>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in StudentAccounts)
            students[p.Email] = await EnsureUserAsync(p, StudentRole);

        Directory.CreateDirectory(uploadRoot);

        foreach (var seed in Courses)
        {
            var courseStart = EnsureWeekday(DateTime.Today.AddDays(seed.StartOffsetDays));
            var leadTeacher = teachers[seed.Teachers[0]];

            var course = new Course
            {
                Name = seed.Name,
                Description = seed.Description,
                StartDate = courseStart,
                CourseTeachers = seed.Teachers.Select(t => new CourseTeacher { TeacherId = teachers[t].Id }).ToList()
            };
            dbContext.Courses.Add(course);
            await dbContext.SaveChangesAsync(ct);

            // Enrollments (the legacy CourseId column is kept in sync with the first course).
            foreach (var email in Enrollments.GetValueOrDefault(seed.Name, []))
            {
                var student = students[email];
                dbContext.CourseStudents.Add(new CourseStudent { CourseId = course.Id, StudentId = student.Id });
                student.CourseId ??= course.Id;
            }

            var moduleStart = courseStart;
            foreach (var m in seed.Modules)
            {
                var module = new Module
                {
                    CourseId = course.Id,
                    Name = m.Name,
                    Description = m.Description,
                    Content = ModuleMaterial.GetValueOrDefault(m.Name),
                    StartDate = moduleStart,
                    EndDate = moduleStart.AddDays(m.LengthDays - 1).AddHours(17)
                };

                foreach (var a in m.Activities)
                {
                    var day = EnsureWeekday(moduleStart.AddDays(a.Day));
                    var isAssignment = a.Type == "Assignment";
                    module.Activities.Add(new Activity
                    {
                        Name = a.Name,
                        Description = a.Description,
                        ActivityTypeId = typeByName[a.Type].Id,
                        StartTime = day.AddHours(a.StartHour),
                        EndTime = isAssignment
                            ? EnsureWeekday(day.AddDays(a.DueInDays)).AddHours(23).AddMinutes(59)
                            : day.AddHours(a.EndHour)
                    });
                }

                dbContext.Modules.Add(module);
                await dbContext.SaveChangesAsync(ct);

                // Module notes + assignment briefs as real downloadable files.
                AddMarkdownDocument(leadTeacher, $"{m.Name} – module notes", "Overview, schedule and reading list for the module.",
                    ModuleNotes(seed, m, module), moduleId: module.Id);

                foreach (var activity in module.Activities.Where(x => x.ActivityTypeId == typeByName["Assignment"].Id))
                {
                    AddMarkdownDocument(leadTeacher, $"{activity.Name} – assignment brief", "Requirements, deadline and grading criteria.",
                        AssignmentBrief(seed, m, activity), activityId: activity.Id);
                }

                moduleStart = module.EndDate.Date.AddDays(1);
            }

            AddMarkdownDocument(leadTeacher, $"{seed.Name} – syllabus", "Course goals, schedule, teachers and assessment.",
                Syllabus(seed, course, teachers), courseId: course.Id);
            AddMarkdownDocument(leadTeacher, "Study guide and code of conduct", "How we work together, attendance and getting help.",
                StudyGuide(seed), courseId: course.Id);

            await dbContext.SaveChangesAsync(ct);
        }

        await SeedSubmissionsAsync(students, teachers, ct);
        logger.LogInformation("Seeded {Courses} courses with real content.", Courses.Length);
    }

    /// <summary>Sample submissions so both the student (Submitted / Missing) and teacher views have data.</summary>
    private async Task SeedSubmissionsAsync(
        Dictionary<string, ApplicationUser> students, Dictionary<string, ApplicationUser> teachers, CancellationToken ct)
    {
        var pastAssignments = await dbContext.Activities
            .Include(a => a.Module).ThenInclude(m => m.Course)
            .Where(a => a.ActivityType.Name == "Assignment" && a.EndTime < DateTime.Now)
            .OrderBy(a => a.EndTime)
            .ToListAsync(ct);

        var enrolled = await dbContext.CourseStudents.ToListAsync(ct);
        var teacherIdByCourse = await dbContext.CourseTeachers
            .GroupBy(t => t.CourseId)
            .ToDictionaryAsync(g => g.Key, g => g.First().TeacherId, ct);

        var feedback = new[]
        {
            "Great work! Clean structure and good test coverage. Next time, extract the menu logic into its own class.",
            "Solid solution that meets all requirements. Watch the naming of your methods – use verbs for actions.",
            "Good start. The core logic works, but error handling is missing when the input file is malformed. Please look at that before the next assignment.",
            "Very well done – the README makes it easy to run the project. Approved."
        };

        var i = 0;
        foreach (var activity in pastAssignments)
        {
            var studentIds = enrolled.Where(e => e.CourseId == activity.Module.CourseId).Select(e => e.StudentId).ToList();

            foreach (var studentId in studentIds)
            {
                i++;
                // Roughly 3 of 4 students hand in; student@test.com misses the last past assignment in each course
                // so the "Missing" state can be tested.
                var isDemoStudent = studentId == students["student@test.com"].Id;
                var isLastPast = pastAssignments.Where(a => a.Module.CourseId == activity.Module.CourseId).Max(a => a.EndTime) == activity.EndTime;
                if ((isDemoStudent && isLastPast) || (!isDemoStudent && i % 4 == 0))
                    continue;

                var late = i % 5 == 0;
                var submission = new Submission
                {
                    StudentId = studentId,
                    ActivityId = activity.Id,
                    Body = $"Here is my solution for \"{activity.Name}\".\nRepository: https://github.com/example/{Slug(activity.Name)}\nI have documented how to run the project in the README.",
                    SubmittedAt = late ? activity.EndTime.AddHours(10) : activity.EndTime.AddDays(-1).AddHours(-3),
                    IsLate = late
                };
                dbContext.Submissions.Add(submission);
                await dbContext.SaveChangesAsync(ct);

                if (teacherIdByCourse.TryGetValue(activity.Module.CourseId, out var teacherId))
                {
                    dbContext.Set<SubmissionComment>().Add(SubmissionComment.CreateNew(submission.Id, teacherId, feedback[i % feedback.Length]));
                }
            }
        }

        await dbContext.SaveChangesAsync(ct);
    }

    // =====================================================================================
    //  Documents (real Markdown files on disk)
    // =====================================================================================

    private string AddMarkdownDocument(ApplicationUser uploader, string displayName, string description, string markdown,
        int? courseId = null, int? moduleId = null, int? activityId = null)
    {
        var bytes = Encoding.UTF8.GetBytes(markdown);
        var storedFileName = $"{Guid.NewGuid():N}.md";
        var filePath = Path.Combine(uploadRoot, storedFileName);
        File.WriteAllBytes(filePath, bytes);

        dbContext.Documents.Add(new Document
        {
            DisplayName = displayName,
            Description = description,
            StoredFileName = storedFileName,
            ContentType = "text/markdown",
            FileSize = bytes.LongLength,
            UploadedAt = DateTime.UtcNow,
            UploadedByUserId = uploader.Id,
            CourseId = courseId,
            ModuleId = moduleId,
            ActivityId = activityId
        });

        return filePath;
    }

    private static string Syllabus(SeedCourse seed, Course course, Dictionary<string, ApplicationUser> teachers)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {seed.Name}").AppendLine();
        sb.AppendLine(seed.Description).AppendLine();
        sb.AppendLine($"**Start date:** {course.StartDate:yyyy-MM-dd}  ");
        sb.AppendLine($"**Teachers:** {string.Join(", ", seed.Teachers.Select(t => teachers[t].UserName))}").AppendLine();
        sb.AppendLine("## Modules").AppendLine();
        var n = 1;
        foreach (var m in seed.Modules)
        {
            sb.AppendLine($"{n++}. **{m.Name}** ({m.LengthDays} days) – {m.Description.Split('\n')[0]}");
        }
        sb.AppendLine().AppendLine("## Assessment").AppendLine();
        sb.AppendLine("- Every module ends with an assignment that must be approved.");
        sb.AppendLine("- Late submissions are accepted but marked as late; talk to your teacher if you need more time.");
        sb.AppendLine("- Active participation in exercises and code reviews is expected.");
        return sb.ToString();
    }

    private static string ModuleNotes(SeedCourse seed, SeedModule m, Module module)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {m.Name}").AppendLine($"*{seed.Name}*").AppendLine();
        sb.AppendLine(m.Description).AppendLine();
        sb.AppendLine($"**Period:** {module.StartDate:yyyy-MM-dd} – {module.EndDate:yyyy-MM-dd}").AppendLine();
        sb.AppendLine("## Schedule").AppendLine();
        sb.AppendLine("| Date | Type | Activity |").AppendLine("|---|---|---|");
        foreach (var a in module.Activities.OrderBy(a => a.StartTime))
        {
            var type = m.Activities.First(x => x.Name == a.Name).Type;
            sb.AppendLine($"| {a.StartTime:ddd yyyy-MM-dd HH:mm} | {type} | {a.Name} |");
        }
        sb.AppendLine().AppendLine("## Learning goals").AppendLine();
        foreach (var a in m.Activities.Where(a => a.Type == "Lecture"))
            sb.AppendLine($"- {a.Name}: {a.Description.Split('\n')[0]}");
        return sb.ToString();
    }

    private static string AssignmentBrief(SeedCourse seed, SeedModule m, Activity activity)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {activity.Name}").AppendLine($"*{seed.Name} – {m.Name}*").AppendLine();
        sb.AppendLine($"**Opens:** {activity.StartTime:ddd yyyy-MM-dd HH:mm}  ");
        sb.AppendLine($"**Deadline:** {activity.EndTime:ddd yyyy-MM-dd HH:mm}").AppendLine();
        sb.AppendLine("## Description").AppendLine();
        sb.AppendLine(activity.Description).AppendLine();
        sb.AppendLine("## Grading").AppendLine();
        sb.AppendLine("- **Approved:** all requirements are met and the code builds and runs.");
        sb.AppendLine("- **Needs revision:** one or more requirements are missing – you will get feedback and can resubmit.");
        sb.AppendLine().AppendLine("Submit through the LMS before the deadline. Late submissions are marked as late.");
        return sb.ToString();
    }

    private static string StudyGuide(SeedCourse seed) =>
        $"""
        # Study guide – {seed.Name}

        ## Daily rhythm
        - 09:00–12:00 lectures and live coding
        - 13:00–16:00 exercises and project work, teachers available for help

        ## Getting help
        1. Search the course files and your notes.
        2. Ask a classmate – explaining is the best way to learn.
        3. Ask a teacher during exercise time or write in the course channel.

        ## Code of conduct
        Be respectful, give constructive feedback in code reviews and credit others' work.
        Report absence to your teacher before 09:00.
        """;

    // =====================================================================================
    //  Users, roles, activity types
    // =====================================================================================

    private async Task<ApplicationUser> EnsureUserAsync(SeedPerson person, string role, string? password = null)
    {
        var user = await userManager.FindByEmailAsync(person.Email);
        if (user is null)
        {
            password ??= seedPassword;
            if (string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException("Seed account password was not configured before account creation.");

            user = new ApplicationUser { UserName = person.UserName, Email = person.Email, EmailConfirmed = true };
            var result = await userManager.CreateAsync(user, password);
            if (!result.Succeeded)
                throw new InvalidOperationException(string.Join("\n", result.Errors.Select(e => e.Description)));
        }
        else if (!user.EmailConfirmed)
        {
            user.EmailConfirmed = true;
            await userManager.UpdateAsync(user);
        }

        if (!await userManager.IsInRoleAsync(user, role))
        {
            var roleResult = await userManager.AddToRoleAsync(user, role);
            if (!roleResult.Succeeded)
                throw new InvalidOperationException(string.Join("\n", roleResult.Errors.Select(e => e.Description)));
        }

        return user;
    }

    private async Task AddRolesAsync(string[] rolenames)
    {
        foreach (string rolename in rolenames)
        {
            if (await roleManager.RoleExistsAsync(rolename)) continue;
            var res = await roleManager.CreateAsync(new IdentityRole { Name = rolename });
            if (!res.Succeeded) throw new Exception(string.Join("\n", res.Errors));
        }
    }

    private async Task<List<ActivityType>> SeedActivityTypesAsync()
    {
        var wanted = new List<ActivityType>
        {
            new() { Name = "Lecture",    Description = "Instructor-led presentation or talk" },
            new() { Name = "Exercise",   Description = "Practical hands-on coding or problem-solving session" },
            new() { Name = "Assignment", Description = "Task submitted by a deadline" },
            new() { Name = "E-Learning", Description = "Self-paced online content or video material" },
            new() { Name = "Other",      Description = "Seminar, code review, presentation or other format" }
        };

        var existing = await dbContext.ActivityTypes.ToListAsync();
        foreach (var type in wanted.Where(w => existing.All(e => !string.Equals(e.Name, w.Name, StringComparison.OrdinalIgnoreCase))))
            dbContext.ActivityTypes.Add(type);

        await dbContext.SaveChangesAsync();
        return await dbContext.ActivityTypes.ToListAsync();
    }

    private async Task EnsureEmailsConfirmedAsync(IEnumerable<string> emails)
    {
        foreach (var email in emails)
        {
            var user = await userManager.FindByEmailAsync(email);
            if (user is null || user.EmailConfirmed) continue;

            user.EmailConfirmed = true;
            var result = await userManager.UpdateAsync(user);
            if (result.Succeeded)
                logger.LogInformation("Marked {Email} as email-confirmed.", email);
            else
                logger.LogWarning("Could not confirm {Email}: {Errors}", email,
                    string.Join(", ", result.Errors.Select(e => e.Description)));
        }
    }

    private async Task EnsureDemoAdminAsync()
    {
        if (string.IsNullOrWhiteSpace(seedPassword)) return;
        await EnsureUserAsync(new SeedPerson("admin@test.com", "admin@test.com"), AdminRole);
    }

    // =====================================================================================
    //  Helpers
    // =====================================================================================

    private static DateTime EnsureWeekday(DateTime date) => date.DayOfWeek switch
    {
        DayOfWeek.Saturday => date.Date.AddDays(2),
        DayOfWeek.Sunday => date.Date.AddDays(1),
        _ => date.Date
    };

    private static string Slug(string text) =>
        new string(text.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
}
