using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.EstadoMaterializado.Frescura;
using CaeManager.Infrastructure.Coordinacion;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Quien recibe un aviso en vivo relee con su propio contexto, nunca con el de quien lo publicó: la ingesta publica dentro de
/// un <see cref="AmbitoTenantExplicito"/>, que va por <see cref="AsyncLocal{T}"/> y cambiaría con qué operación se
/// autoriza la relectura del circuito. Con los notificadores y el despachador de Blazor reales.
/// </summary>
public class AvisosSinContextoDeQuienPublicaTests
{
    private static readonly Guid Tenant = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000b0");
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_mensaje_no_lleva_al_circuito_el_ambito_de_la_ingesta(bool despachadorOcupado)
    {
        var notificador = new NotificadorMensajesTiempoReal(NullLogger<NotificadorMensajesTiempoReal>.Instance);
        await ComprobarAsync(
            alRecibir => notificador.Suscribir(Tenant, _ => alRecibir()),
            () => notificador.PublicarAsync(new MensajeWhatsAppRecibidoEvent(Tenant, Guid.NewGuid())),
            despachadorOcupado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_cambio_de_estado_no_lleva_al_circuito_el_ambito_de_quien_lo_publica(bool despachadorOcupado)
    {
        var notificador = new NotificadorEstadoTenant();
        await ComprobarAsync(
            alRecibir => notificador.Suscribir(Tenant, aviso => { _ = alRecibir(); }),
            () =>
            {
                notificador.Publicar(new AvisoCambioEstado(Tenant, 2, []));
                return Task.CompletedTask;
            },
            despachadorOcupado);
    }

    private static async Task ComprobarAsync(
        Func<Func<Task>, IDisposable> suscribir, Func<Task> publicar, bool despachadorOcupado)
    {
        var despachador = Dispatcher.CreateDefault();
        var visto = new TaskCompletionSource<(Guid? Antes, Guid? TrasEsperar, string Cultura)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var culturaAnterior = CultureInfo.CurrentUICulture;

        // La persona usa la aplicación en catalán; quien publica, en castellano.
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
        using var suscripcion = suscribir(() => despachador.InvokeAsync(async () =>
        {
            var antes = AmbitoTenantExplicito.TenantIdActual;
            await Task.Yield();
            visto.TrySetResult((antes, AmbitoTenantExplicito.TenantIdActual, CultureInfo.CurrentUICulture.Name));
        }));
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");

        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var dentro = new ManualResetEventSlim();
        var ocupacion = despachadorOcupado
            ? Task.Run(() => despachador.InvokeAsync(() => { dentro.Set(); soltar.Task.Wait(Plazo); }))
            : Task.CompletedTask;
        if (despachadorOcupado) dentro.Wait(Plazo).Should().BeTrue();

        try
        {
            using (AmbitoTenantExplicito.Establecer(Tenant))
            {
                var publicacion = publicar();
                soltar.SetResult();
                await publicacion;
                AmbitoTenantExplicito.TenantIdActual.Should().Be(Tenant, "quien publica conserva su ámbito");
            }

            var (antes, trasEsperar, cultura) = await visto.Task.WaitAsync(Plazo);
            antes.Should().BeNull("el circuito no entra en el ámbito de quien publica");
            trasEsperar.Should().BeNull();
            cultura.Should().Be("ca-ES", "lo que se repinta va en el idioma de quien lo mira");
        }
        finally
        {
            CultureInfo.CurrentUICulture = culturaAnterior;
            await ocupacion;
        }
    }
}
