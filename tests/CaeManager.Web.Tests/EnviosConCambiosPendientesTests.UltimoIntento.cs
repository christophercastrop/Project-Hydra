using CaeManager.Application.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El intento que registra una respuesta ya enviada sin comparar la versión de la conversación de la que salió. Que consta
/// aunque todos choquen lo prueba <c>ReintentosDelRegistro</c>; aquí, que quien tenía cargada la conversación se entera.
/// </summary>
public partial class EnviosConCambiosPendientesTests
{
    public static TheoryData<string, bool> ViasEIntento
    {
        get
        {
            var casos = new TheoryData<string, bool>();
            foreach (var via in new[] { Correo, CorreoDeVega, WhatsApp, Migracion, Recordatorio })
            {
                casos.Add(via, false);
                casos.Add(via, true);
            }

            return casos;
        }
    }

    /// <summary>
    /// La conversación tiene ya un mensaje posterior, así que su fecha no avanza: solo puede hacer chocar a la otra persona que
    /// registrar la respuesta renueve la versión.
    /// </summary>
    [Theory]
    [MemberData(nameof(ViasEIntento))]
    public async Task Lo_decidido_sin_conocer_la_respuesta_choca_al_guardarse(string via, bool enElUltimoIntento)
    {
        CaeManagerDbContext? otraPersona = null;
        Conversacion? cargada = null;
        async Task CargarAsync()
        {
            otraPersona!.ChangeTracker.Clear();
            cargada = await otraPersona.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        }

        var choques = 0;
        await using var circuito = await AbrirAsync(via, enElUltimoIntento
            ? [ChocanLosQueComparan(async () =>
            {
                choques++;
                await AsignarDesdeOtroCircuitoAsync(Guid.NewGuid());
                // Lo que lee tras el último choque es lo mismo que encontrará el intento que no compara.
                await CargarAsync();
            }, via: via)]
            : []);
        await using var otro = otraPersona = CrearContexto(_tenant);
        await otro.Conversaciones.Where(c => c.Id == _hiloId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.FechaUltimoMensajeUtc, DateTime.UtcNow.AddDays(1)));
        ProveedorDe(via).AlAceptar = CargarAsync;

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        choques.Should().Be(enElUltimoIntento ? 3 : 0, "control del instrumento");
        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1, "control: la respuesta consta");
        cargada!.Asignar(Guid.NewGuid());
        var guardar = () => otraPersona.SaveChangesAsync();
        await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>("se decidió sin conocer la respuesta que ahora consta");
    }

    /// <summary>La respuesta ya salió de esta conversación: consta en ella, sea ahora de quien sea, y no deshace lo que hizo la otra persona.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_antes_del_ultimo_intento_la_conversacion_cambia_de_titular_y_se_cierra_la_respuesta_consta_en_ella(string via)
    {
        var otroClienteEmpresarial = Guid.NewGuid();
        var choques = 0;
        await using var circuito = await AbrirAsync(via, ChocanLosQueComparan(async () =>
        {
            if (++choques < 3)
            {
                await AsignarDesdeOtroCircuitoAsync(Guid.NewGuid());
                return;
            }

            await using var otro = CrearContexto(_tenant);
            var hilo = await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId);
            hilo.AsignarCliente(otroClienteEmpresarial);
            hilo.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow).EsExitoso.Should().BeTrue();
            await otro.SaveChangesAsync();
        }, via: via));

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        choques.Should().Be(3, "control del instrumento");
        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        var guardada = await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        guardada.ClienteId.Should().Be(otroClienteEmpresarial);
        guardada.Estado.Should().Be(EstadoConversacion.Cerrada);
        _trazas.Errores.Should().BeEmpty();
    }

    /// <summary>El último intento se confirma, se pierde la respuesta y la base lo repite entero.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_la_base_repite_el_ultimo_intento_ya_confirmado_la_respuesta_consta_una_vez(string via)
    {
        await using var circuito = await AbrirAsync(via, ChocanLosQueComparan(() => AsignarDesdeOtroCircuitoAsync(Guid.NewGuid()), via: via));
        var transaccion = new SeRepiteTrasConfirmarse(circuito);

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios => servicios.AddSingleton<ITransaccionDeComando>(transaccion)))
            .EsExitoso.Should().BeTrue();

        transaccion.Confirmados.Should().Be(1, "control del instrumento: la primera vez se confirmó y la segunda no guardó nada");
        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        _trazas.Errores.Should().BeEmpty();
    }

    /// <summary>El Tenant propietario se comprueba con la conversación bloqueada: si ya es de otro, no se escribe ni se renueva nada en ella.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_antes_del_ultimo_intento_la_conversacion_pasa_a_otro_Tenant_propietario_no_se_escribe_en_ella(string via)
    {
        var otroTenant = Guid.NewGuid();
        var version = Guid.Empty;
        var choques = 0;
        await using var circuito = await AbrirAsync(via, ChocanLosQueComparan(async () =>
        {
            await AsignarDesdeOtroCircuitoAsync(Guid.NewGuid());
            if (++choques < 3)
                return;
            await using var otro = CrearContexto(_tenant);
            version = (await otro.Conversaciones.AsNoTracking().SingleAsync(c => c.Id == _hiloId)).Version;
            await otro.Conversaciones.Where(c => c.Id == _hiloId).ExecuteUpdateAsync(s => s.SetProperty(c => c.TenantId, otroTenant));
        }, via: via));

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue("repetirlo lo enviaría otra vez");

        choques.Should().Be(3, "control del instrumento");
        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(otroTenant);
        (await lectura.Mensajes.IgnoreQueryFilters().CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(0);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).Version.Should().Be(version);
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain("Requiere reconciliación manual").And.Contain(_hiloId.ToString());
    }
}