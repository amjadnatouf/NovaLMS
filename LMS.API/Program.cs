using LMS.API.Extensions;
using LMS.API.Services;
using LMS.Infractructure.Data;
using Microsoft.EntityFrameworkCore;

namespace LMS.API;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.ConfigureSql(builder.Configuration);
        builder.Services.ConfigureControllers();

        builder.Services.RegisterLazy();
        builder.Services.AddRepositories();
        builder.Services.AddServiceLayer();


        builder.Services.AddFileStorage(builder.Environment);

        builder.Services.ConfigureAuthentication(builder.Configuration);
        builder.Services.ConfigureIdentity(builder.Environment);

        builder.Services.AddHostedService<DataSeedHostingService>();
        builder.Services.AddAutoMapper(cfg => { }, typeof(MapperProfile));
        builder.Services.ConfigureCors(builder.Environment, builder.Configuration);
        builder.Services.ConfigureSwagger();


        var app = builder.Build();

        // Automatically apply pending EF Core migrations on startup
        using (var scope = app.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            dbContext.Database.Migrate();
        }

        app.ConfigureExceptionHandler();

        // API documentation is for local development only; it is not exposed in Production.
        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI(opt =>
            {
                opt.SwaggerEndpoint("/swagger/v1/swagger.json", "v1");
            });
        }

        if (!app.Environment.IsDevelopment())
            app.UseHsts();

        app.UseHttpsRedirection();
        app.UseRouting();
        app.UseCors("NovaFrontend");

        app.UseAuthentication();
        app.UseAuthorization();

        app.UseDocumentFileStorage();

        app.MapControllers();

        app.Run();
    }
}
