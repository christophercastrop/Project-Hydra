using System.Data.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// R-07: la resolución agrupada de la bandeja (<see cref="ContextoOperativoConversacionService.ResolverVariasAsync"/>) da,
/// hilo a hilo, lo mismo que <see cref="ContextoOperativoConversacionService.ResolverAsync"/> sobre las mismas Asignaciones de
/// Operación, y además el Operador CAE esperado en cada caso de la regla: operación raíz sola, operación externa acotada a un
/// Cliente empresarial, operación parcial por una dimensión diferida, hilo sin Cliente empresarial y Tenant activo distinto
/// del Tenant propietario. La resolución agrupada lee las operaciones del Tenant propietario una sola vez.
/// </summary>
public class ContextoOperativoConversacionEquivalenciaTests : IAsyncLifetime
{
    [Fact]
    public async Task Con_solo_la_operacion_raiz_todo_hilo_lo_opera_el_Tenant_propietario()
    {
        var propietario = await TenantAsync("Tenant propietario");
        await RaizAsync(propietario);

        var resuelto = await ResolverDeLasDosFormasAsync(propietario, propietario,
            new(null, null), new(Guid.NewGuid(), null), new(null, Guid.NewGuid()));

        resuelto.Values.Should().OnlyContain(o => o != null && o.OperadorCaeTenantId == propietario);
    }

    [Fact]
    public async Task Una_operacion_externa_acotada_a_un_Cliente_empresarial_opera_solo_sus_hilos()
    {
        var propietario = await TenantAsync("Tenant propietario");
        await RaizAsync(propietario);
        var acotado = await ClienteEmpresarialAsync(propietario, "B12345674");
        var otro = await ClienteEmpresarialAsync(propietario, "B10380202");
        var operador = await ExternaAsync(propietario, AmbitoAsignacion.DeRelacionCliente(acotado));
        CoordenadasConversacion delAcotado = new(acotado, null), delOtro = new(otro, null),
            sinNada = new(null, null), soloEmpresa = new(null, Guid.NewGuid());

        var resuelto = await ResolverDeLasDosFormasAsync(propietario, propietario, delAcotado, delOtro, sinNada, soloEmpresa);

        resuelto[delAcotado]!.OperadorCaeTenantId.Should().Be(operador, "AmbitoRelacionClienteId igual: la opera el Operador CAE externo");
        resuelto[delOtro]!.OperadorCaeTenantId.Should().Be(propietario, "AmbitoRelacionClienteId distinto: cae en la raíz");
        resuelto[sinNada].Should().BeNull("sin Cliente empresarial, una operación acotada a una relación no determina el Operador CAE");
        resuelto[soloEmpresa].Should().BeNull("la Empresa sola no identifica el Cliente empresarial del hilo");
    }

    [Theory]
    [InlineData("Centro")]
    [InlineData("Trabajador")]
    [InlineData("Proyecto")]
    public async Task Una_operacion_parcial_por_una_dimension_diferida_no_determina_el_Operador_CAE(string dimension)
    {
        var propietario = await TenantAsync("Tenant propietario");
        await RaizAsync(propietario);
        var cliente = await ClienteEmpresarialAsync(propietario, "B10380228");
        await ExternaAsync(propietario, await AmbitoParcialAsync(propietario, cliente, dimension));

        var resuelto = await ResolverDeLasDosFormasAsync(propietario, propietario,
            new(cliente, null), new(Guid.NewGuid(), null), new(null, null));

        resuelto.Values.Should().OnlyContain(o => o == null, $"una operación parcial por {dimension} no identifica el hilo");
    }

    [Fact]
    public async Task Con_un_Tenant_activo_distinto_del_Tenant_propietario_ningun_hilo_se_resuelve()
    {
        var propietario = await TenantAsync("Tenant propietario");
        var activo = await TenantAsync("Otro Tenant activo");
        await RaizAsync(propietario);
        CoordenadasConversacion[] hilos = [new(null, null), new(Guid.NewGuid(), null), new(null, Guid.NewGuid())];

        var desdeElPropietario = await ResolverDeLasDosFormasAsync(propietario, propietario, hilos);
        var desdeOtro = await ResolverDeLasDosFormasAsync(activo, propietario, hilos);

        desdeElPropietario.Values.Should().OnlyContain(o => o != null, "el instrumento: desde el Tenant propietario sí se resuelve");
        desdeOtro.Values.Should().OnlyContain(o => o == null);
    }

    [Fact]
    public async Task Varios_Tenants_propietarios_y_varios_Clientes_empresariales_en_la_misma_pagina_dan_el_calendario_de_cada_hilo()
    {
        var propietario = await TenantAsync("Tenant propietario activo");
        var otroPropietario = await TenantAsync("Otro Tenant propietario");
        await RaizAsync(propietario);
        await RaizAsync(otroPropietario);
        var acotado = await ClienteEmpresarialAsync(propietario, "B10380244");
        var operador = await ExternaAsync(propietario, AmbitoAsignacion.DeRelacionCliente(acotado));
        var delAcotado = Hilo(propietario, "Cliente empresarial acotado", acotado, null);
        var delAcotadoRepetido = Hilo(propietario, "Mismo Cliente empresarial acotado", acotado, null);
        var deOtroCliente = Hilo(propietario, "Otro Cliente empresarial", Guid.NewGuid(), null);
        var sinCliente = Hilo(propietario, "Sin Cliente empresarial", null, Guid.NewGuid());
        // Un Cliente empresarial sin operación externa: sin la guarda de Tenant, la raíz del otro Tenant propietario lo operaría.
        var clienteDelOtro = await ClienteEmpresarialAsync(otroPropietario, "B10380269");
        var deOtroPropietario = Hilo(otroPropietario, "Hilo de otro Tenant propietario", clienteDelOtro, null);
        Conversacion[] conversaciones = [delAcotado, delAcotadoRepetido, deOtroCliente, sinCliente, deOtroPropietario];

        await using var contexto = CrearContexto(propietario);
        var plazos = new PlazosConversacionService(Servicio(contexto, propietario),
            Microsoft.Extensions.Options.Options.Create(new CalendariosOperadorCaeOptions
            {
                Festivos = new() { [operador] = [new DateOnly(2026, 10, 23)] }
            }));

        var agrupado = await plazos.ObtenerCalendariosAsync(conversaciones, CancellationToken.None);

        agrupado.Keys.Should().BeEquivalentTo(conversaciones.Select(c => c.Id));
        foreach (var conversacion in conversaciones)
            Vence(agrupado[conversacion.Id]).Should().Be(Vence(await plazos.ObtenerCalendarioAsync(conversacion, CancellationToken.None)),
                conversacion.Asunto);
        Vence(agrupado[delAcotado.Id]).Should().NotBe(Vence(agrupado[deOtroCliente.Id]),
            "el instrumento: el festivo del Operador CAE externo mueve el vencimiento frente al de la raíz");
        agrupado[sinCliente.Id].Should().BeNull("sin Cliente empresarial, la operación acotada a una relación no determina el Operador CAE");
        agrupado[deOtroPropietario.Id].Should().BeNull(
            "solo se resuelve el Tenant propietario activo, aunque la raíz del otro Tenant propietario operaría su Cliente empresarial");
    }

    [Fact]
    public async Task La_resolucion_agrupada_lee_las_operaciones_del_Tenant_propietario_una_sola_vez()
    {
        var propietario = await TenantAsync("Tenant propietario");
        await RaizAsync(propietario);
        CoordenadasConversacion[] hilos = [new(null, null), new(Guid.NewGuid(), null), new(null, Guid.NewGuid())];
        var contador = new ContadorLecturas();
        await using var contexto = CrearContexto(propietario, contador);
        var servicio = Servicio(contexto, propietario);

        var agrupado = await servicio.ResolverVariasAsync(propietario, hilos, CancellationToken.None);
        var lecturasAgrupadas = contador.Lecturas;
        foreach (var hilo in hilos)
            await servicio.ResolverAsync(propietario, hilo.ClienteEmpresarialId, hilo.EmpresaId, CancellationToken.None);
        var lecturasUnaAUna = contador.Lecturas - lecturasAgrupadas;

        agrupado.Values.Should().OnlyContain(o => o != null && o.OperadorCaeTenantId == propietario,
            "el instrumento: los hilos pasan por la lectura y no por la guarda de Tenant");
        lecturasUnaAUna.Should().Be(hilos.Length, "el instrumento: cada ResolverAsync lee las operaciones");
        lecturasAgrupadas.Should().Be(1, "la resolución agrupada lee las operaciones del Tenant propietario una sola vez");
    }

    /// <summary>
    /// Resuelve los hilos de una vez y uno a uno con el mismo servicio y afirma que coinciden. Devuelve la resolución agrupada.
    /// </summary>
    private async Task<IReadOnlyDictionary<CoordenadasConversacion, OperacionDeConversacion?>> ResolverDeLasDosFormasAsync(
        Guid tenantActivo, Guid propietario, params CoordenadasConversacion[] hilos)
    {
        await using var contexto = CrearContexto(tenantActivo);
        var servicio = Servicio(contexto, tenantActivo);

        var agrupado = await servicio.ResolverVariasAsync(propietario, hilos, CancellationToken.None);

        agrupado.Keys.Should().BeEquivalentTo(hilos.Distinct());
        foreach (var hilo in hilos)
            agrupado[hilo].Should().Be(
                await servicio.ResolverAsync(propietario, hilo.ClienteEmpresarialId, hilo.EmpresaId, CancellationToken.None),
                $"la resolución agrupada de {hilo} es la de ResolverAsync");
        return agrupado;
    }

    // La resolución no usa el directorio, las notificaciones ni el guardado: solo los necesita AvisarCriticaAsync.
    private static ContextoOperativoConversacionService Servicio(CaeManagerDbContext contexto, Guid tenantActivo) =>
        new(contexto, new TenantActualAmbiental { TenantId = tenantActivo }, null!, null!, null!, null!);

    private static Conversacion Hilo(Guid propietario, string asunto, Guid? clienteEmpresarial, Guid? empresa)
    {
        var conversacion = new Conversacion(asunto, clienteEmpresarial, empresaId: empresa);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(conversacion, propietario);
        return conversacion;
    }

    private static DateTimeOffset? Vence(CalendarioLaboralOperadorCae? calendario) => calendario is null
        ? null
        : PlazosConversacionService.Vencimiento(PrioridadConversacion.Normal, DateTimeOffset.Parse("2026-10-22T11:00:00+02:00"), calendario);

    private async Task<Guid> TenantAsync(string nombre)
    {
        await using var contexto = CrearContexto(null);
        var tenant = new Tenant(nombre);
        contexto.Tenants.Add(tenant);
        await contexto.SaveChangesAsync();
        return tenant.Id;
    }

    private async Task RaizAsync(Guid propietario)
    {
        await using var contexto = CrearContexto(propietario);
        var ahora = DateTime.UtcNow;
        contexto.AsignacionesOperacion.Add(AsignacionOperacion.Raiz(propietario, ServicioCae.Outbound, ahora.AddDays(-1), ahora));
        await contexto.SaveChangesAsync();
    }

    /// <summary>Operación externa Outbound amparada por su DelegacionTenant de origen, con un Operador CAE externo nuevo.</summary>
    private async Task<Guid> ExternaAsync(Guid propietario, AmbitoAsignacion ambito)
    {
        var operador = await TenantAsync("Operador CAE externo");
        await using var contexto = CrearContexto(propietario);
        var ahora = DateTime.UtcNow;
        OperacionExternaAmparada.Agregar(contexto, AsignacionOperacion.Externa(propietario, operador, ServicioCae.Outbound,
            ambito, ahora.AddDays(-1), null, ahora));
        await contexto.SaveChangesAsync();
        return operador;
    }

    private async Task<Guid> ClienteEmpresarialAsync(Guid propietario, string cif)
    {
        await using var contexto = CrearContexto(propietario);
        var cliente = Empresa.CrearComoCliente($"Cliente empresarial {cif}", cif, false, null, null);
        contexto.Empresas.Add(cliente);
        await contexto.SaveChangesAsync();
        return cliente.Id;
    }

    /// <summary>Ámbito acotado por una sola dimensión diferida, que apunta a un registro real del Tenant propietario (FK compuesta).</summary>
    private async Task<AmbitoAsignacion> AmbitoParcialAsync(Guid propietario, Guid cliente, string dimension)
    {
        await using var contexto = CrearContexto(propietario);
        var propia = new Empresa("Empresa propia de prueba");
        contexto.Empresas.Add(propia);
        var centro = new Centro(cliente, cliente, "Centro de prueba");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();

        switch (dimension)
        {
            case "Centro":
                return new AmbitoAsignacion(CentroId: centro.Id);
            case "Trabajador":
                var trabajador = Trabajador.DeEmpresa(propia.Id, "Nora", "Vidal", "12345678Z");
                contexto.Trabajadores.Add(trabajador);
                await contexto.SaveChangesAsync();
                return new AmbitoAsignacion(TrabajadorId: trabajador.Id);
            case "Proyecto":
                var proyecto = Proyecto.Crear(cliente, centro.Id, "Obra de prueba", DiaDeNegocio.Hoy(), null, null);
                contexto.Proyectos.Add(proyecto);
                await contexto.SaveChangesAsync();
                return new AmbitoAsignacion(ProyectoId: proyecto.Id);
            default:
                throw new ArgumentOutOfRangeException(nameof(dimension), dimension, null);
        }
    }

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto(null);
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private CaeManagerDbContext CrearContexto(Guid? tenant, ContadorLecturas? contador = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual));
        if (contador is not null) opciones.AddInterceptors(contador);

        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class ContadorLecturas : DbCommandInterceptor
    {
        private int _lecturas;

        public int Lecturas => _lecturas;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _lecturas);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _lecturas);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
