using MBL.ConfigurationScopedService;
using WebApiSample;
using WebApiSample.Showcase;

var builder = WebApplication.CreateBuilder(args);

// Runtime overrides (PUT /config) so every demo can be driven from Swagger.  Added last, so overrides win.
var runtime_configuration = builder.Configuration.AddRuntimeConfiguration();
builder.Services.AddSingleton(runtime_configuration);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Named options instances of the same type
builder.Services.Configure<MyOptions>(MyOptionKeys.Options1, builder.Configuration.GetSection("MyOptions1"));
builder.Services.Configure<MyOptions>(MyOptionKeys.Options2, builder.Configuration.GetSection("MyOptions2"));

// Each MyService is keyed and gets it's own named options instance.
// Service1's factory throws when MyOptions1:WorkValue is "throw".  Set it while the app is running to see a failed rebuild
// keep the previous instance in service, then set it to anything else to recover.
builder.Services.AddKeyedConfigurationScoped<MyOptions, MyService>(MyServiceKeys.Service1, b => b
    .WithOptionsName(MyOptionKeys.Options1)
    .UseFactory((sp, options) =>
    {
        if (options.WorkValue == "throw")
        {
            throw new InvalidOperationException("MyOptions1:WorkValue is \"throw\"; refusing to build Service1.");
        }

        return new MyService(options);
    }));

// Uncomment DrainBeforeSwap to see how the background service's 10 second scope delays api calls during a swap, and how
// the swap is abandoned (old instance kept) when it takes longer than the drain timeout.
builder.Services.AddKeyedConfigurationScoped<MyOptions, MyService>(MyServiceKeys.Service2, b => b
    .WithOptionsName(MyOptionKeys.Options2)
    .UseFactory((sp, options) => new MyService(options))
    //.DrainBeforeSwap(TimeSpan.FromSeconds(15))
    .WarnWhenPhaseOutExceeds(TimeSpan.FromSeconds(30)));

// One registration per style of using the library; see Showcase/ShowcaseController.cs and GET /showcase
builder.Services.AddShowcase(builder.Configuration);

// One health check covers every configuration scoped service
builder.Services.AddHealthChecks().AddCheck<ConfigurationScopedServicesHealthCheck>("configuration-scoped-services");

// Our background service keeps the scope open for 10 seconds.
builder.Services.AddSingleton<IHostedService, MyBackgroundService>(
    sp => new MyBackgroundService(MyServiceKeys.Service1, sp.GetRequiredKeyedService<IServiceScopeFactory<MyService>>(MyServiceKeys.Service1)));

builder.Services.AddSingleton<IHostedService, MyBackgroundService>(
    sp => new MyBackgroundService(MyServiceKeys.Service2, sp.GetRequiredKeyedService<IServiceScopeFactory<MyService>>(MyServiceKeys.Service2)));

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        options.EnableTryItOutByDefault();
        options.SwaggerEndpoint("/openapi/v1.json", "ConfigurationScopedService samples");
        options.DocumentTitle = "ConfigurationScopedService samples";

        // Groups are numbered; list them in that order
        options.ConfigObject.AdditionalItems["tagsSorter"] = "alpha";
    });

    app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapScenarios();
app.MapRuntimeConfiguration();
app.MapControllers();
app.MapShowcaseMinimalApis();
app.MapHealthChecks("/health");

app.Run();

namespace WebApiSample
{
    public class MyServiceKeys
    {
        public const string Service1 = nameof(Service1);
        public const string Service2 = nameof(Service2);
    }

    public class MyOptionKeys
    {
        public const string Options1 = nameof(Options1);
        public const string Options2 = nameof(Options2);
    }

    public class MyOptions : IEquatable<MyOptions>
    {
        public bool Enabled { get; set; }
        public string WorkValue { get; set; } = "";

        public bool Equals(MyOptions? other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Enabled == other.Enabled && WorkValue == other.WorkValue;
        }

        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((MyOptions) obj);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Enabled, WorkValue);
        }
    }

    public class MyService
    {
        private readonly MyOptions _options;

        public MyService(MyOptions options)
        {
            _options = options;
        }

        public bool IsEnabled()
        {
            return _options.Enabled;
        }

        public string DoWork()
        {
            if (!IsEnabled())
            {
                throw new InvalidOperationException("Service is not enabled");
            }

            return _options.WorkValue;
        }
    }
}