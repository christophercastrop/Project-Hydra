using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarIntencionConversacion;
using CaeManager.Application.Comunicaciones.Commands.GenerarRespuestaSugerida;
using CaeManager.Application.Comunicaciones.Commands.ResolverRespuestaSugerida;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRespuestaSugerida;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// La respuesta sugerida y la intención de un hilo se autorizan con las anclas que hay en la base. El circuito ya tiene la
/// conversación rastreada (abrió el hilo cuando era de su cartera), otra persona la reasigna desde otro contexto y el
/// circuito vuelve a pedir: con la instancia rastreada seguía dentro del alcance. Vive aquí porque necesita el rastreo del
/// <see cref="CaeManagerDbContext"/> real. La frontera entre Tenants bajo RLS la mide <c>RespuestaSugeridaBajoRlsTests</c>.
/// </summary>
public class RespuestaSugeridaTrasReasignarElHiloEnOtroCircuitoTests : HiloReasignadoEnOtroCircuito
{
    [Fact]
    public async Task La_consulta_deja_de_dar_la_sugerencia_del_hilo_reasignado_fuera_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        (await ObtenerAsync(circuito)).Should().NotBeNull("control: el hilo está en la cartera");

        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        (await ObtenerAsync(circuito)).Should().BeNull();
    }

    [Fact]
    public async Task La_consulta_da_la_sugerencia_del_hilo_que_entra_en_la_cartera()
    {
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        (await ObtenerAsync(circuito)).Should().BeNull("control: el hilo está fuera de la cartera");

        await ReasignarDesdeOtroCircuitoAsync(_clienteEmpresarialEnCartera);

        (await ObtenerAsync(circuito)).Should().NotBeNull();
    }

    /// <summary>Lo decide el filtro de Tenant en SQL, también con el hilo rastreado: es un control, no depende del rastreo.</summary>
    [Fact]
    public async Task La_consulta_no_da_la_sugerencia_de_otro_Tenant_aunque_el_hilo_este_rastreado()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        await using var circuito = CrearContexto(tenant);
        await circuito.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        (await ObtenerAsync(circuito)).Should().NotBeNull("control: es del Tenant de la sesión");

        tenant.TenantId = Guid.NewGuid();

        (await ObtenerAsync(circuito)).Should().BeNull();
    }

    [Theory]
    [InlineData(AccionRespuestaSugerida.Insertar)]
    [InlineData(AccionRespuestaSugerida.Descartar)]
    public async Task No_se_resuelve_la_sugerencia_del_hilo_reasignado_fuera_de_la_cartera(AccionRespuestaSugerida accion)
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        var resultado = await ResolverAsync(circuito, accion);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Sugerencia.NoEncontrada");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RespuestasSugeridas.SingleAsync()).Estado.Should().Be(EstadoRespuestaSugerida.Propuesta);
    }

    [Fact]
    public async Task No_se_genera_una_sugerencia_en_el_hilo_reasignado_fuera_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        // El alcance es lo primero que se decide: con el usuario sin identificar, pasar de ahí daría «Sugerencia.SinAutor».
        var resultado = await new GenerarRespuestaSugeridaCommandHandler(
                circuito, new ConversacionRepository(circuito), new RespuestaSugeridaRepository(circuito), null!, null!, null!, null!, Cartera,
                Doble.De<ICurrentUserService>(), null!, circuito, circuito)
            .Handle(new(_conversacionId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
    }

    [Fact]
    public async Task No_se_confirma_la_intencion_del_hilo_reasignado_fuera_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        var resultado = await Crear<ConfirmarIntencionConversacionCommandHandler>(circuito)
            .Handle(new(_conversacionId, IntencionCae.UrgenciaAcceso), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.IntencionesConversacion.SingleAsync()).ConfirmadaPorPersona.Should().BeFalse();
    }

    [Fact]
    public async Task Con_el_hilo_en_la_cartera_se_confirma_la_intencion_y_se_guarda()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await Crear<ConfirmarIntencionConversacionCommandHandler>(circuito)
            .Handle(new(_conversacionId, IntencionCae.UrgenciaAcceso), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.IntencionesConversacion.SingleAsync()).IntencionActual.Should().Be(IntencionCae.UrgenciaAcceso);
    }

    /// <summary>La carrera entre decidir el acceso y guardar en otra tabla: la frena la versión de la conversación.</summary>
    [Theory]
    [InlineData(AccionRespuestaSugerida.Insertar)]
    [InlineData(AccionRespuestaSugerida.Confirmar)]
    [InlineData(AccionRespuestaSugerida.Descartar)]
    [InlineData(null)]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_escribe(AccionRespuestaSugerida? accion)
    {
        var estadoPrevio = EstadoRespuestaSugerida.Propuesta;
        if (accion == AccionRespuestaSugerida.Confirmar)
        {
            // Solo se confirma la que ya se insertó.
            await using var otro = CrearContexto(_tenant);
            (await ResolverAsync(otro, AccionRespuestaSugerida.Insertar)).EsExitoso.Should().BeTrue();
            estadoPrevio = EstadoRespuestaSugerida.SinRevisar;
        }
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var reasignada = false;
        circuito.SavingChanges += (_, _) =>
        {
            if (reasignada)
                return;
            reasignada = true;
            ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid()).GetAwaiter().GetResult();
        };

        // Sin accion, confirma la intención. ConcurrenciaBehavior convierte la excepción en el conflicto de siempre.
        var guardar = async () => accion is { } a
            ? await ResolverAsync(circuito, a)
            : await Crear<ConfirmarIntencionConversacionCommandHandler>(circuito)
                .Handle(new(_conversacionId, IntencionCae.UrgenciaAcceso), CancellationToken.None);

        await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>();
        reasignada.Should().BeTrue("control: el cambio ajeno ocurre al guardar");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RespuestasSugeridas.SingleAsync()).Estado.Should().Be(estadoPrevio);
        (await comprobacion.IntencionesConversacion.SingleAsync()).ConfirmadaPorPersona.Should().BeFalse();
    }

    private Task<Result> ResolverAsync(CaeManagerDbContext circuito, AccionRespuestaSugerida accion) =>
        new ResolverRespuestaSugeridaCommandHandler(
                new ConversacionRepository(circuito), new RespuestaSugeridaRepository(circuito), Cartera,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito, circuito)
            .Handle(new(_sugerencia.Id, accion), CancellationToken.None);

    private Task<RespuestaSugeridaDto?> ObtenerAsync(CaeManagerDbContext circuito) =>
        Crear<ObtenerRespuestaSugeridaQueryHandler>(circuito).Handle(new(_conversacionId), CancellationToken.None);
}
