using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Rdc.Platform;

/// <summary>
/// A backend module. Modules never reference each other (enforced by architecture tests);
/// they share only Rdc.Platform abstractions and Rdc.Contracts DTOs. Entity types stay internal
/// to the owning module so no other module can query its tables.
/// </summary>
public interface IModule
{
    string Name { get; }
    void Register(IServiceCollection services, IConfiguration config) { }
    void MapEndpoints(IEndpointRouteBuilder app) { }
}
