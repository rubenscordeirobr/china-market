using ChinaMarket.Worker.Supplier;

var builder = Host.CreateApplicationBuilder(args);
// Composição extraída para WorkerStartup (reuso pelo WorkerHostFactory dos testes de integração, 01-07)
WorkerStartup.Configure(builder);
await builder.Build().RunAsync();
