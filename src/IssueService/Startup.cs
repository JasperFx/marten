using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IssueService.Controllers;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;

namespace IssueService;

public class Startup
{
    public Startup(IConfiguration configuration)
    {
        Configuration = configuration;
    }

    public IConfiguration Configuration { get; }

    // This method gets called by the runtime. Use this method to add services to the container.
    public void ConfigureServices(IServiceCollection services)
    {
#region sample_integration_use_scheme_name
        services.AddMarten(sp =>
        {
            var options = new StoreOptions();
            options.Connection(ConnectionSource.ConnectionString);
            var martenSettings = sp.GetRequiredService<IOptions<MartenSettings>>().Value;

            if (!string.IsNullOrEmpty(martenSettings.SchemaName))
            {
                options.Events.DatabaseSchemaName = martenSettings.SchemaName;
                options.DatabaseSchemaName = martenSettings.SchemaName;
            }

            // A document type with version metadata disabled — used to prove StreamOne emits
            // no ETag when there is no mt_version column to derive one from.
            options.Schema.For<VersionlessDoc>().Metadata(m => m.Version.Enabled = false);

            if (martenSettings.UseStringStreamIdentity)
            {
                options.Events.StreamIdentity = StreamIdentity.AsString;
                options.Projections.Snapshot<NamedOrder>(SnapshotLifecycle.Inline);
            }
            else
            {
                // NOTE: Order is only a projection target under Guid stream identity, so the
                // /minimal/order-doc endpoint only carries a revision-derived ETag on hosts built
                // from this branch. Tests asserting that ETag must use the Guid-identity fixture.
                options.Projections.Snapshot<Order>(SnapshotLifecycle.Inline);

                // GH-6322: found by its natural key
                options.Projections.Snapshot<KeyedOrder>(SnapshotLifecycle.Inline);

                // An EventProjection (not an aggregate projection) so its output document is NOT
                // swept into numeric revisions by ProjectionDocumentPolicy.
                options.Projections.Add<OrderTouchProjection>(ProjectionLifecycle.Inline);
            }

            return options;
        }).UseLightweightSessions();
#endregion
        services.AddControllers();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo {Title = "IssueService", Version = "v1"});
        });
    }

    // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
            app.UseSwagger();
            app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "IssueService v1"));
        }

        app.UseRouting();

        app.UseAuthorization();

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
            endpoints.MapStreamingMinimalEndpoints();
        });
    }
}
