var bld = WebApplication.CreateBuilder(args);
bld.Services
   .AddSingleton(TimeProvider.System)
   .AddAuthenticationJwtBearer(s => s.SigningKey = bld.Configuration["Auth:JwtKey"])
   .AddAuthorization()
   .AddFastEndpoints(o => o.SourceGeneratorDiscoveredTypes = DiscoveredTypes.All)
   .SwaggerDocument();

var app = bld.Build();
app.UseAuthentication()
   .UseAuthorization()
   .UseFastEndpoints(
       c =>
       {
           c.Binding.ReflectionCache.AddFromRepro();
           c.Errors.UseProblemDetails();
       })
   .UseSwaggerGen();
app.Run();