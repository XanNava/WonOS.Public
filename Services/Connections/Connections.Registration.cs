using Microsoft.Extensions.DependencyInjection;

namespace WonOS.Services.Connections;

// The only place the connections module's interfaces are bound to classes (compare AddWonOSNightreign).
public static class ConnectionsServiceCollectionExtensions {
	public static IServiceCollection AddWonOSConnections(this IServiceCollection services) {
		services.AddSingleton<ConnectionVault>();
		services.AddSingleton<ConnectionConfig>();
		services.AddSingleton<NetHealth>();
		services.AddSingleton<PageDataToken>();
		services.AddSingleton<PageDataStore>();
		services.AddSingleton<PageDataReceiver>();
		services.AddWonOSRouters();
		return services;
	}
}
