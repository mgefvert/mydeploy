using DotNetCommons.Commands;
using DotNetCommons.Security;
using Microsoft.Extensions.DependencyInjection;

return await CommandActionRegistry.RunAsync(args, services => services.AddSingleton<MySqlCnfReader>());
