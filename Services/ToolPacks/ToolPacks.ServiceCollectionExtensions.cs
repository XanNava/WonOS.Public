using WonOS.Services.Contracts;

using Microsoft.Extensions.DependencyInjection;

namespace WonOS.Services.ToolPacks;

// Everything tool packs need, registered by the service itself so Core
// only has to call AddWonOSToolPacks(). Core's SystemShell reads
// IToolPackStore for "?" completion.
public static class ToolPackServiceCollectionExtensions {
	public static IServiceCollection AddWonOSToolPacks(
		this IServiceCollection services) {

		services.AddSingleton<IToolPackStore, ToolPackStore>();
		services.AddSingleton<ToolPackLearner>();
		services.AddSingleton<IServiceCommandLayer, ToolPackCommandLayer>();

		return services;
	}
}
