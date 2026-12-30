var builder = DistributedApplication.CreateBuilder(args);

var db = builder.AddPostgres("postgres", port: 55432)
    .WithDataVolume("ripple-pgdata")
    .AddDatabase("ripple");

// Pin the FRONT (proxy) ports so 5100/5200 are stable addresses the Angular dashboard's dev proxy
// (proxy.conf.json → :5200) and any bookmarks can rely on. We pin `port` only, NOT `targetPort`: the
// worker runs 3 replicas, and Aspire's proxy load-balances the single front port across each replica's
// OWN (auto-assigned) target port — pinning targetPort would make the three replicas collide. So each
// replica's console log shows its internal target port, while 5100/5200 stay the reachable front doors.
builder.AddProject<Projects.x86cc_Ripple_Sample_WebAPI>("webapi")
    .WithReference(db)
    .WithHttpEndpoint(port: 5100, name: "dashboard")
    .WithExternalHttpEndpoints()
    .WaitFor(db);

var worker = builder.AddProject<Projects.x86cc_Ripple_Sample_Worker>("worker")
    .WithReference(db)
    .WithHttpEndpoint(port: 5200, name: "dashboard")
    .WithExternalHttpEndpoints()
    .WaitFor(db)
    .WithReplicas(3);

// Optional: put the dashboard behind a sign-in, with a throwaway Keycloak holding the demo users of
// keycloak/ripple-realm.json (viewer/viewer and operator/operator).
//   RIPPLE_SAMPLE_AUTH=true dotnet run --project x86cc.Ripple.Sample.AppHost
if (string.Equals(builder.Configuration["RIPPLE_SAMPLE_AUTH"], "true", StringComparison.OrdinalIgnoreCase))
{
    var keycloak = builder.AddContainer("keycloak", "quay.io/keycloak/keycloak", "26.8.4")
        .WithArgs("start-dev", "--import-realm")
        .WithBindMount("keycloak", "/opt/keycloak/data/import", isReadOnly: true)
        .WithHttpEndpoint(port: 8085, targetPort: 8080, name: "http")
        .WithHttpHealthCheck("/realms/ripple", endpointName: "http");

    worker.WithEnvironment("Oidc__Authority", "http://localhost:8085/realms/ripple")
        .WithEnvironment("Oidc__ClientId", "ripple-dashboard")
        .WithEnvironment("Oidc__ClientSecret", "ripple-demo-secret")
        .WaitFor(keycloak);
}

builder.Build().Run();
