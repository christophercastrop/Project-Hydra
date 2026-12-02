using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;
using ContextoPrueba = CaeManager.Web.Tests.ClienteActivoEndpointsAutorizacionTests.ContextoPrueba;

namespace CaeManager.Web.Tests;

/// <summary>
/// Q25, opción B (IN-D6; PR-4 del diseño): cada entrada Inbound del selector de papel lleva la marca
/// <see cref="ClienteAutorizadoDto.EsDeMiCartera"/>, cierta solo si la persona tiene una Asignación de Cartera vigente
/// bajo una Asignación de Operación Inbound de su Operador CAE que autoriza esa entrada. Es presentación: no cambia qué
/// entradas salen. Handler real sobre SQLite con el contexto de prueba del POST <c>/cuenta/cliente-activo</c>; no
/// sustituye los tests PostgreSQL/RLS de CI.
/// </summary>
public class ObtenerClientesAutorizadosMarcaDeMiCarteraTests
{
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly Guid OtroUsuario = Guid.NewGuid();

    private sealed class Usuaria(Guid origen, string rol, PapelActivo papel = PapelActivo.SinPapel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Usuario);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(origen);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class TenantActivo(Guid id) : ITenantActual
    {
        public Guid? TenantId { get; } = id;
    }

    private sealed record Escenario(ContextoPrueba Db, Tenant Origen, Tenant OtroOperador, Tenant Norte, Tenant Sur);

    private static async Task<Escenario> CrearAsync()
    {
        var db = await ClienteActivoEndpointsAutorizacionTests.CrearContexto();
        var origen = new Tenant("Operador CAE externo");
        var otroOperador = new Tenant("Otro Operador CAE externo");
        var norte = new Tenant("Empresa Norte");
        var sur = new Tenant("Empresa Sur");
        db.AddRange(origen, otroOperador, norte, sur);
        await db.SaveChangesAsync();
        return new Escenario(db, origen, otroOperador, norte, sur);
    }

    /// <summary>Asignación de Operación Inbound del Tenant entero, amparada por la línea Inbound del Tenant.</summary>
    private static AsignacionOperacion Inbound(Escenario e, Tenant tenant, Tenant? operador = null)
    {
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Externa(tenant.Id, (operador ?? e.Origen).Id, ServicioCae.Inbound,
            AmbitoAsignacion.Universal, ahora.AddDays(-5), null, ahora);
        e.Db.Add(operacion);
        e.Db.TenantsConLineaInbound.Add(tenant.Id);
        return operacion;
    }

    /// <summary>Asignación de Operación Outbound amparada por su DelegacionTenant, sin cartera.</summary>
    private static void Outbound(Escenario e, Tenant tenant)
    {
        var ahora = DateTime.UtcNow;
        var delegacion = new DelegacionTenant(e.Origen.Id, tenant.Id);
        var operacion = AsignacionOperacion.Externa(tenant.Id, e.Origen.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            ahora.AddDays(-5), null, ahora);
        operacion.FijarOrigen(delegacion);
        e.Db.AddRange(delegacion, operacion);
    }

    private static AsignacionCartera Cartera(
        Escenario e, AsignacionOperacion operacion, Guid? usuario = null, DateTime? desde = null, DateTime? hasta = null)
    {
        var ahora = DateTime.UtcNow;
        var cartera = AsignacionCartera.Externa(operacion, usuario ?? Usuario, "GestorCae", AmbitoAsignacion.Universal,
            desde ?? ahora.AddDays(-3), hasta, ahora);
        e.Db.Add(cartera);
        return cartera;
    }

    private static Task<IReadOnlyList<ClienteAutorizadoDto>> Pedir(Escenario e, string rol, bool porPapel = true) =>
        new ObtenerClientesAutorizadosQueryHandler(e.Db, e.Db, new Usuaria(e.Origen.Id, rol))
            .Handle(new ObtenerClientesAutorizadosQuery { PorPapel = porPapel }, default);

    private static ClienteAutorizadoDto EntradaInbound(IReadOnlyList<ClienteAutorizadoDto> entradas, Tenant tenant) =>
        entradas.Should().ContainSingle(c => c.TenantId == tenant.Id && c.Servicio == ServicioCae.Inbound).Subject;

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    public async Task Con_cartera_Inbound_vigente_la_entrada_Inbound_es_de_mi_cartera(string rol)
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        Cartera(e, Inbound(e, e.Norte));
        await e.Db.SaveChangesAsync();

        EntradaInbound(await Pedir(e, rol), e.Norte).EsDeMiCartera.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_cartera_la_entrada_Inbound_no_es_de_mi_cartera()
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        Inbound(e, e.Norte);
        await e.Db.SaveChangesAsync();

        EntradaInbound(await Pedir(e, "DireccionCae"), e.Norte).EsDeMiCartera.Should().BeFalse(
            "la persona llega por la Asignación de Operación del Tenant entero, pero no tiene cartera en ese Tenant");
    }

    [Theory]
    [InlineData("cerrada")]
    [InlineData("caducada")]
    [InlineData("suspendida")]
    [InlineData("programada")]
    [InlineData("vigente con inicio futuro")]
    public async Task Una_cartera_que_no_esta_vigente_no_marca(string caso)
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        var ahora = DateTime.UtcNow;
        var operacion = Inbound(e, e.Norte);
        var cartera = caso switch
        {
            "caducada" => Cartera(e, operacion, desde: ahora.AddDays(-3), hasta: ahora.AddDays(-1)),
            "programada" or "vigente con inicio futuro" => Cartera(e, operacion, desde: ahora.AddDays(1)),
            _ => Cartera(e, operacion),
        };
        if (caso == "cerrada") cartera.Cerrar(MotivoCierreAsignacion.Revocada, ahora);
        if (caso == "suspendida") cartera.Suspender();
        // Activar() no mira la fecha: el estado queda Vigente y solo la cláusula VigenciaDesde <= ahora la excluye
        // (a «programada» la excluye ya el estado Programada).
        if (caso == "vigente con inicio futuro") cartera.Activar();
        await e.Db.SaveChangesAsync();

        EntradaInbound(await Pedir(e, "DireccionCae"), e.Norte).EsDeMiCartera.Should().BeFalse();
    }

    [Fact]
    public async Task La_cartera_de_otra_persona_no_marca()
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        Cartera(e, Inbound(e, e.Norte), usuario: OtroUsuario);
        await e.Db.SaveChangesAsync();

        EntradaInbound(await Pedir(e, "DireccionCae"), e.Norte).EsDeMiCartera.Should().BeFalse();
    }

    [Fact]
    public async Task Una_cartera_bajo_una_Asignacion_de_Operacion_de_otro_Operador_CAE_no_marca_ni_anade_entradas()
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        Inbound(e, e.Norte);
        await e.Db.SaveChangesAsync();
        var antes = await Pedir(e, "DireccionCae");

        // La misma persona con cartera vigente bajo Asignaciones de Operación Inbound de OTRO Operador CAE: en el Tenant
        // «Empresa Norte», sobre el que su Operador CAE tiene Asignación de Operación Inbound, la del otro está
        // suspendida (en PostgreSQL solo una Asignación de Operación Inbound vigente del Tenant entero por Tenant); en el
        // Tenant «Empresa Sur», sobre el que su Operador CAE no tiene Asignación de Operación, está vigente.
        var deOtroEnNorte = Inbound(e, e.Norte, operador: e.OtroOperador);
        Cartera(e, deOtroEnNorte);
        deOtroEnNorte.Suspender();
        Cartera(e, Inbound(e, e.Sur, operador: e.OtroOperador));
        await e.Db.SaveChangesAsync();
        var despues = await Pedir(e, "DireccionCae");

        EntradaInbound(despues, e.Norte).EsDeMiCartera.Should().BeFalse();
        despues.Should().NotContain(c => c.TenantId == e.Sur.Id);
        despues.Should().Equal(antes);
    }

    /// <summary>
    /// La marca solo mira las Asignaciones de Operación que autorizan la entrada: una cartera vigente colgada de otra
    /// Asignación de Operación Inbound del mismo Operador CAE sobre el mismo Tenant que no autoriza (suspendida) no marca.
    /// </summary>
    [Fact]
    public async Task Una_cartera_bajo_una_Asignacion_de_Operacion_que_no_autoriza_la_entrada_no_marca()
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        var suspendida = Inbound(e, e.Norte);
        Cartera(e, suspendida);
        suspendida.Suspender();
        Inbound(e, e.Norte);
        await e.Db.SaveChangesAsync();

        EntradaInbound(await Pedir(e, "DireccionCae"), e.Norte).EsDeMiCartera.Should().BeFalse();
    }

    [Fact]
    public void El_selector_conserva_la_marca_al_rehacer_las_entradas_con_papel_del_marco()
    {
        var origen = new ClienteAutorizadoDto(Guid.NewGuid(), "Operador CAE externo", EsOrigen: true);
        var norte = new ClienteAutorizadoDto(Guid.NewGuid(), "Empresa Norte", EsOrigen: false, EsGestionadoPorOperacion: true);
        var sur = new ClienteAutorizadoDto(Guid.NewGuid(), "Empresa Sur", EsOrigen: false, EsGestionadoPorOperacion: true);
        var porPapel = new[]
        {
            origen,
            norte with { Servicio = ServicioCae.Outbound },
            norte with { Servicio = ServicioCae.Inbound, EsDeMiCartera = true },
            sur with { Servicio = ServicioCae.Inbound, EsDeMiCartera = false },
        };

        var entradas = CaeManager.Web.Components.Layout.SelectorClienteActivo.ConPapeles([origen, norte], porPapel);

        entradas.Select(c => (c.TenantId, c.Servicio, c.EsDeMiCartera)).Should().Equal(
            (origen.TenantId, (ServicioCae?)null, (bool?)null),
            (norte.TenantId, ServicioCae.Outbound, null),
            (norte.TenantId, ServicioCae.Inbound, true),
            (sur.TenantId, ServicioCae.Inbound, false));
    }

    [Fact]
    public async Task La_marca_no_aplica_fuera_de_las_entradas_Inbound()
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        Outbound(e, e.Norte);
        Cartera(e, Inbound(e, e.Norte));
        // Vía heredada sobre Empresa Sur: DelegacionTenant vigente con la fila del usuario.
        var delegacion = new DelegacionTenant(e.Origen.Id, e.Sur.Id);
        e.Db.AddRange(delegacion, new AsignacionOperadorDelegado(delegacion.Id, Usuario, "GestorCae"));
        await e.Db.SaveChangesAsync();

        var porPapel = await Pedir(e, "DireccionCae");

        porPapel.Should().Contain(c => c.EsOrigen)
            .And.Contain(c => c.Servicio == ServicioCae.Outbound)
            .And.Contain(c => c.TenantId == e.Sur.Id && c.Servicio == null);
        porPapel.Where(c => c.Servicio != ServicioCae.Inbound).Should().OnlyContain(c => c.EsDeMiCartera == null,
            "el origen, la vía heredada y las entradas de Outbound no son entradas Inbound");
        EntradaInbound(porPapel, e.Norte).EsDeMiCartera.Should().BeTrue();

        (await Pedir(e, "DireccionCae", porPapel: false)).Should().OnlyContain(c => c.EsDeMiCartera == null,
            "la lista por Tenant de los demás lectores no lleva la marca");
    }

    [Fact]
    public async Task La_lista_de_entradas_es_identica_con_y_sin_cartera()
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        Outbound(e, e.Norte);
        var norte = Inbound(e, e.Norte);
        Inbound(e, e.Sur);
        await e.Db.SaveChangesAsync();
        var sinCartera = await Pedir(e, "DireccionCae");

        Cartera(e, norte);
        await e.Db.SaveChangesAsync();
        var conCartera = await Pedir(e, "DireccionCae");

        conCartera.Select(c => c with { EsDeMiCartera = null }).Should().Equal(
            sinCartera.Select(c => c with { EsDeMiCartera = null }),
            "la marca no filtra ni amplía: mismas entradas, en el mismo orden y con los mismos datos");
        EntradaInbound(conCartera, e.Norte).EsDeMiCartera.Should().BeTrue();
        EntradaInbound(conCartera, e.Sur).EsDeMiCartera.Should().BeFalse();
        EntradaInbound(sinCartera, e.Norte).EsDeMiCartera.Should().BeFalse();
    }

    [Theory]
    [InlineData("GestorCae", true)]
    [InlineData("DireccionCae", false)]
    [InlineData("DireccionCae", true)]
    public async Task Para_el_Tenant_activo_alcanzado_solo_por_Inbound_la_entrada_lleva_la_marca(string rol, bool conCartera)
    {
        var e = await CrearAsync();
        await using var _ = e.Db;
        var operacion = Inbound(e, e.Sur);
        if (conCartera) Cartera(e, operacion);
        await e.Db.SaveChangesAsync();

        var lista = await new ObtenerClientesAutorizadosQueryHandler(e.Db, e.Db,
                new Usuaria(e.Origen.Id, rol, PapelActivo.Inbound), tenantActual: new TenantActivo(e.Sur.Id))
            .Handle(new ObtenerClientesAutorizadosQuery { ParaTenantActivo = true }, default);

        EntradaInbound(lista, e.Sur).EsDeMiCartera.Should().Be(conCartera);
        lista.Where(c => c.Servicio != ServicioCae.Inbound).Should().OnlyContain(c => c.EsDeMiCartera == null);
    }
}
