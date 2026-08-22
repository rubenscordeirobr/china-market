using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace ChinaMarket.Web.Hubs;

/// <summary>Hub de progresso de scraping: <c>ScrapeRunUpdated</c> é enviado a todos os conectados (arquitetura §6).</summary>
[Authorize]
public sealed class ScrapeHub : Hub;
