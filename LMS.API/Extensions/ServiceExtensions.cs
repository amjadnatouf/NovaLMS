using Domain.Contracts.Storage;
using LMS.API.DependencyInjection;
using LMS.Infractructure.Data;
using LMS.Infractructure.Repositories;
using LMS.Infrastructure.Storage;
using LMS.Presentation;
using LMS.Services;
using LMS.Services.Access;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Filters;


namespace LMS.API.Extensions;

public static class ServiceExtensions
{
    public static void ConfigureCors(this IServiceCollection services, IHostEnvironment environment, IConfiguration configuration)
    {
        var productionOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];

        services.AddCors(options =>
        {
            options.AddPolicy("NovaFrontend", policy =>
                policy.SetIsOriginAllowed(origin =>
                {
                    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                        return false;

                    if (environment.IsDevelopment())
                    {
                        return (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
                               uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
                    }

                    return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                           productionOrigins.Contains(uri.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase);
                })
                .AllowAnyMethod()
                .AllowAnyHeader());
        });
    }

    public static void ConfigureSwagger(this IServiceCollection services) =>
                services.AddEndpointsApiExplorer()
               .AddSwaggerGen(setup =>
               {
                   setup.EnableAnnotations();

                   setup.SwaggerDoc("v1", new OpenApiInfo
                   {
                       Title = "LMS API",
                       Version = "v1"
                   });


                   setup.AddSecurityDefinition("bearer", new OpenApiSecurityScheme
                   {
                       In = ParameterLocation.Header,
                       Description = "Paste in JWT access token",
                       Name = "Authorization",
                       Type = SecuritySchemeType.Http,
                       BearerFormat = "JWT",
                       Scheme = "bearer"
                   });

                   setup.OperationFilter<SecurityRequirementsOperationFilter>(true, "bearer");

               });


    public static void ConfigureControllers(this IServiceCollection services)
    {
        services.AddControllers(opt =>
        {
            opt.ReturnHttpNotAcceptable = true;
            opt.Filters.Add(new ProducesAttribute("application/json"));

        })
                .AddNewtonsoftJson()
                .AddApplicationPart(typeof(AssemblyReference).Assembly);
    }

    public static void ConfigureSql(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlServer(configuration.GetConnectionString("ApplicationDbContext") ?? throw new InvalidOperationException("Connection string 'ApplicationDbContext' not found.")));
    }

    public static void RegisterLazy(this IServiceCollection services)
    {
        services.AddScoped(typeof(Lazy<>), typeof(LazyResolver<>));

    }
    public static void AddRepositories(this IServiceCollection services)
    {
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        services.AddScoped<ICourseRepository, CourseRepository>();
        services.AddScoped<IModuleRepository, ModuleRepository>();
        services.AddScoped<IActivityTypeRepository, ActivityTypeRepository>();
        services.AddScoped<IActivityRepository, ActivityRepository>();
        services.AddScoped<IDocumentRepository, DocumentRepository>();
        services.AddScoped<ISubmissionRepository, SubmissionRepository>();
    }

    public static void AddServiceLayer(this IServiceCollection services)
    {
        services.AddScoped<IServiceManager, ServiceManager>();

        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<ICourseService, CourseService>();
        services.AddScoped<IModuleService, ModuleService>();
        services.AddScoped<IActivityTypeService, ActivityTypeService>();
        services.AddScoped<IActivityService, ActivityService>();
        services.AddScoped<IDocumentService, DocumentService>();
        services.AddScoped<ISubmissionService, SubmissionService>();

        // User Service
        services.AddScoped<IUserService, UserService>();
        services.AddScoped(provider => new Lazy<IUserService>(() => provider.GetRequiredService<IUserService>()));

        services.AddScoped<IStudentCourseService, StudentCourseService>();

        services.AddScoped<ILmsAccessService, LmsAccessService>();
        services.AddScoped<ILmsRelationResolver, LmsRelationResolver>();
        services.AddScoped<IUserAccessContext, UserAccessContext>();
        services.AddScoped<IUserAccessContextFactory, UserAccessContextFactory>();

        services.AddScoped<IDocumentManager, DocumentManager>();
    }
}
