#region

using Mehrak.Application.Hsr.Anomaly;
using Mehrak.Application.Hsr.Character;
using Mehrak.Application.Hsr.CharList;
using Mehrak.Application.Hsr.EndGame;
using Mehrak.Application.Hsr.Memory;
using Mehrak.Application.Hsr.RealTimeNotes;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Domain;
using Mehrak.Domain.Card;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Services;
using Mehrak.GameApi.Hsr.Types;

#endregion

namespace Mehrak.Application.Hsr;

internal static class HsrApplicationServiceExtensions
{
    internal static IServiceCollection AddHsrApplicationServices(this IServiceCollection services)
    {
        services.AddKeyedTransient<IApplicationService, HsrCharacterApplicationService>(CommandName.Hsr.Character);
        services.AddSingleton<ICardService<HsrCharacterInformation>, HsrCharacterCardService>();
        services.RegisterAsyncInitializableFor<ICardService<HsrCharacterInformation>, HsrCharacterCardService>();

        services.AddKeyedTransient<IApplicationService, HsrCharListApplicationService>(CommandName.Hsr.CharList);
        services.AddSingleton<ICardService<IEnumerable<HsrCharacterInformation>>, HsrCharListCardService>();
        services.RegisterAsyncInitializableFor<ICardService<IEnumerable<HsrCharacterInformation>>, HsrCharListCardService>();

        services.AddKeyedTransient<IApplicationService, HsrEndGameApplicationService>(CommandName.Hsr.PureFiction);
        services.AddKeyedTransient<IApplicationService, HsrEndGameApplicationService>(CommandName.Hsr.ApocalypticShadow);

        services.AddKeyedSingleton<ICardService<HsrEndInformation>, HsrPureFictionCardService>(HsrEndGameMode.PureFiction);
        // Disposable renderers must survive the hosted service's initialization scope.
        services.AddSingleton<IAsyncInitializable>(sp =>
            (HsrPureFictionCardService)sp.GetRequiredKeyedService<ICardService<HsrEndInformation>>(HsrEndGameMode.PureFiction));

        services.AddKeyedSingleton<ICardService<HsrEndInformation>, HsrApocalypticShadowCardService>(HsrEndGameMode.ApocalypticShadow);
        services.AddSingleton<IAsyncInitializable>(sp =>
            (HsrApocalypticShadowCardService)sp.GetRequiredKeyedService<ICardService<HsrEndInformation>>(HsrEndGameMode.ApocalypticShadow));

        services.AddKeyedTransient<IApplicationService, HsrMemoryApplicationService>(CommandName.Hsr.Memory);
        services.AddSingleton<ICardService<HsrMemoryInformation>, HsrMemoryCardService>();
        services.AddSingleton<IAsyncInitializable>(sp =>
            (HsrMemoryCardService)sp.GetRequiredService<ICardService<HsrMemoryInformation>>());

        services.AddKeyedTransient<IApplicationService, HsrAnomalyApplicationService>(CommandName.Hsr.Anomaly);
        services.AddSingleton<ICardService<HsrAnomalyInformation>, HsrAnomalyCardService>();
        services.RegisterAsyncInitializableFor<ICardService<HsrAnomalyInformation>, HsrAnomalyCardService>();

        services.AddKeyedTransient<IApplicationService, HsrRealTimeNotesApplicationService>(CommandName.Hsr.RealTimeNotes);

        return services;
    }
}
