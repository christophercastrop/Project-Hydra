using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>
/// La vía de Operación Inbound de <see cref="TenantsBeneficiariosAutorizados"/> (B-02b; DN-21; decisión de Chris del
/// 2026-11-16, opción A): una Asignación de Operación Inbound externa se ampara sola, sin DelegacionTenant, con la línea
/// Inbound vigente del Tenant TCE, y se elige explícitamente. Nunca se cruza con la vía de Outbound: cada operación
/// autoriza solo por el predicado de su servicio.
/// </summary>
public class ViaDeOperacionInboundTests
{
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly Guid OperadorCaeExterno = Guid.NewGuid();
    private static readonly Guid TenantTce = Guid.NewGuid();
    private static readonly DateTime Ahora = DateTime.UtcNow;

    /// <summary>Sin ninguna DelegacionTenant: la vía Inbound no la necesita, y la de Outbound sin ella falla cerrada.</summary>
    private static readonly TenantsQueryContextFalso SinDelegaciones = new();

    private static T ConEstado<T>(T asignacion, EstadoAsignacion estado) where T : class
    {
        typeof(T).GetProperty("Estado")!.SetValue(asignacion, estado);
        return asignacion;
    }

    private static AsignacionOperacion Inbound(
        AmbitoAsignacion? ambito = null, Guid? operador = null, Guid? propietario = null, DateTime? hasta = null) =>
        ConEstado(AsignacionOperacion.Externa(
            propietario ?? TenantTce, operador ?? OperadorCaeExterno, ServicioCae.Inbound, ambito ?? AmbitoAsignacion.Universal,
            Ahora.AddDays(-10), hasta, Ahora), EstadoAsignacion.Vigente);

    private static AsignacionCartera Cartera(AsignacionOperacion operacion, Guid? usuario = null) =>
        ConEstado(AsignacionCartera.Externa(
            operacion, usuario ?? Usuario, "GestorCae", AmbitoAsignacion.Universal, Ahora.AddDays(-1), null, Ahora),
            EstadoAsignacion.Vigente);

    /// <summary>
    /// Catálogo en memoria con la línea Inbound vigente en <paramref name="conLinea"/>: el papel de
    /// <c>app_operacion_inbound_amparada</c> en PostgreSQL.
    /// </summary>
    private sealed class ConLineaInbound(
        IEnumerable<AsignacionOperacion> operaciones, IEnumerable<AsignacionCartera> carteras, IEnumerable<Guid> conLinea,
        IEnumerable<Guid>? suspendidos = null) : IOperacionesQueryContext
    {
        private readonly OperacionesEnMemoria _interno = new(operaciones, carteras, delegaciones: []);
        private readonly HashSet<Guid> _conLinea = conLinea.ToHashSet();
        private readonly List<Guid> _suspendidos = suspendidos?.ToList() ?? [];

        public IQueryable<AsignacionOperacion> AsignacionesOperacion => _interno.AsignacionesOperacion;
        public IQueryable<AsignacionCartera> AsignacionesCartera => _interno.AsignacionesCartera;
        public IQueryable<Guid> TenantsSuspendidosIds => new TestAsyncQueryable<Guid>(_suspendidos.AsQueryable());
        public IQueryable<DelegacionTenant> DelegacionesTenant => _interno.DelegacionesTenant;

        public IQueryable<AsignacionOperacion> OperacionesInboundAmparadas =>
            AsignacionesOperacion.Where(o => o.Servicio == ServicioCae.Inbound && _conLinea.Contains(o.PropietarioTenantId));
    }

    private static Task<Guid?> ElegirInbound(IOperacionesQueryContext contexto, string? rol) =>
        TenantsBeneficiariosAutorizados.OperacionInboundQueAutorizaAsync(
            contexto, Usuario, OperadorCaeExterno, TenantTce, rol, Ahora, default);

    private static Task<ServicioCae?> Revalidar(IOperacionesQueryContext contexto, Guid operacionId, string? rol) =>
        TenantsBeneficiariosAutorizados.ServicioQueAutorizaLaOperacionAsync(
            contexto, SinDelegaciones, Usuario, OperadorCaeExterno, TenantTce, operacionId, rol, Ahora, default);

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    [InlineData("GestorCae")]
    public async Task Un_perfil_de_organizacion_abre_con_papel_Inbound_la_operacion_del_Tenant_entero_sin_DelegacionTenant(string rol)
    {
        var operacion = Inbound();
        var contexto = new ConLineaInbound([operacion], [], [TenantTce]);

        (await ElegirInbound(contexto, rol)).Should().Be(operacion.Id);
        (await Revalidar(contexto, operacion.Id, rol)).Should().Be(ServicioCae.Inbound);
        (await TenantsBeneficiariosAutorizados.SigueAutorizadoPorOperacionAsync(
            contexto, SinDelegaciones, Usuario, OperadorCaeExterno, TenantTce, operacion.Id, rol, Ahora, default)).Should().BeTrue();
    }

    [Fact]
    public async Task Sin_la_linea_Inbound_vigente_del_Tenant_TCE_ninguna_operacion_Inbound_autoriza()
    {
        var operacion = Inbound();
        var contexto = new ConLineaInbound([operacion], [Cartera(operacion)], conLinea: []);

        (await ElegirInbound(contexto, "Administrador")).Should().BeNull();
        (await ElegirInbound(contexto, "GestorCae")).Should().BeNull();
        (await Revalidar(contexto, operacion.Id, "Administrador")).Should().BeNull();
    }

    /// <summary>
    /// Q25, opción B (DECISION_LOG Q25; «Solo Inbound», Chris 2026-11-30): el Gestor CAE abre con papel Inbound la
    /// Asignación de Operación Inbound del Tenant entero de su Operador CAE sin Asignación de Cartera. Su cartera, la de otra
    /// persona o una cerrada no cambian nada: en Inbound la cartera es la cola por defecto, no un límite. Antes de Q25 hacía
    /// falta su cartera vigente bajo la operación.
    /// </summary>
    [Fact]
    public async Task El_Gestor_CAE_abre_con_papel_Inbound_la_operacion_del_Tenant_entero_sin_Asignacion_de_Cartera()
    {
        var operacion = Inbound();
        var deOtro = Cartera(operacion, usuario: Guid.NewGuid());
        var cerrada = ConEstado(Cartera(operacion), EstadoAsignacion.Cerrada);

        foreach (var carteras in new[] { Array.Empty<AsignacionCartera>(), [deOtro, cerrada], [Cartera(operacion)] })
        {
            var contexto = new ConLineaInbound([operacion], carteras, [TenantTce]);
            (await ElegirInbound(contexto, "GestorCae")).Should().Be(operacion.Id);
            (await Revalidar(contexto, operacion.Id, "GestorCae")).Should().Be(ServicioCae.Inbound);
            (await TenantsBeneficiariosAutorizados.SigueAutorizadoPorOperacionAsync(
                contexto, SinDelegaciones, Usuario, OperadorCaeExterno, TenantTce, operacion.Id, "GestorCae", Ahora, default))
                .Should().BeTrue();
            (await TenantsBeneficiariosAutorizados.RolEnTenantDelegadoAsync(
                contexto, SinDelegaciones, Usuario, OperadorCaeExterno, TenantTce, operacion.Id, "GestorCae", "GestorCae", Ahora,
                default)).Should().Be("GestorCae");
        }
    }

    /// <summary>
    /// La vía Inbound no lee la Asignación de Cartera (Q25, § 4 del diseño): con un catálogo cuyo
    /// <see cref="IOperacionesQueryContext.AsignacionesCartera"/> falla al leerse, elige y revalida igual para todos los
    /// perfiles. La vía de Outbound del Gestor CAE sí la lee (control: el mismo catálogo la hace fallar).
    /// </summary>
    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    [InlineData("GestorCae")]
    public async Task La_via_Inbound_no_lee_ninguna_Asignacion_de_Cartera(string rol)
    {
        var operacion = Inbound();
        var contexto = new SinCarteraLegible(new ConLineaInbound([operacion], [], [TenantTce]));

        (await ElegirInbound(contexto, rol)).Should().Be(operacion.Id);
        TenantsBeneficiariosAutorizados.OperacionesInboundQueAutorizan(contexto, Usuario, OperadorCaeExterno, rol, Ahora)
            .Select(o => o.Id).Should().Equal(operacion.Id);
    }

    [Fact]
    public async Task Control_la_via_de_Outbound_del_Gestor_CAE_si_lee_la_Asignacion_de_Cartera()
    {
        var contexto = new SinCarteraLegible(new ConLineaInbound([Inbound()], [], [TenantTce]));

        var leer = () => TenantsBeneficiariosAutorizados.OperacionQueAutorizaAsync(
            contexto, SinDelegaciones, Usuario, OperadorCaeExterno, TenantTce, "GestorCae", Ahora, default);

        await leer.Should().ThrowAsync<InvalidOperationException>("el instrumento ve una lectura de la cartera");
    }

    /// <summary>
    /// «Solo Inbound»: en Outbound nada cambia. Un Gestor CAE con papel Outbound no abre la Asignación de Operación Outbound
    /// del Tenant entero de su Operador CAE sin su Asignación de Cartera, aunque la Inbound del mismo Tenant TCE sí le abra
    /// el papel Inbound; con su cartera de Outbound, sí la abre (control).
    /// </summary>
    [Fact]
    public async Task Con_papel_Outbound_el_Gestor_CAE_sigue_necesitando_su_Asignacion_de_Cartera()
    {
        var inbound = Inbound();
        var outbound = ConEstado(AsignacionOperacion.Externa(
            TenantTce, OperadorCaeExterno, ServicioCae.Outbound, AmbitoAsignacion.Universal, Ahora.AddDays(-30), null, Ahora),
            EstadoAsignacion.Vigente);

        async Task<(Guid? Outbound, Guid? Inbound, ServicioCae? Revalidada)> Elegir(IEnumerable<AsignacionCartera> carteras)
        {
            var amparadas = new OperacionesEnMemoria([inbound, outbound], carteras);
            var contexto = new ConLineaInboundSobre(amparadas, [TenantTce]);
            var delegaciones = DelegacionesEnMemoria.VigentesDe(amparadas);
            return (
                await TenantsBeneficiariosAutorizados.OperacionQueAutorizaAsync(
                    contexto, delegaciones, Usuario, OperadorCaeExterno, TenantTce, "GestorCae", Ahora, default),
                await ElegirInbound(contexto, "GestorCae"),
                await TenantsBeneficiariosAutorizados.ServicioQueAutorizaLaOperacionAsync(
                    contexto, delegaciones, Usuario, OperadorCaeExterno, TenantTce, outbound.Id, "GestorCae", Ahora, default));
        }

        var sinCartera = await Elegir([]);
        sinCartera.Outbound.Should().BeNull("en Outbound el Gestor CAE sigue acotado por su cartera");
        sinCartera.Revalidada.Should().BeNull();
        sinCartera.Inbound.Should().Be(inbound.Id, "en Inbound entra por la operación de su Operador CAE");

        var soloCarteraInbound = await Elegir([Cartera(inbound)]);
        soloCarteraInbound.Outbound.Should().BeNull("una cartera bajo la Inbound no abre la Outbound");

        var conCartera = await Elegir([Cartera(outbound)]);
        conCartera.Outbound.Should().Be(outbound.Id, "control: con su cartera de Outbound, sí");
        conCartera.Revalidada.Should().Be(ServicioCae.Outbound);
    }

    /// <summary>Un catálogo cuya Asignación de Cartera no se puede leer: si alguien la consulta, el test falla.</summary>
    private sealed class SinCarteraLegible(IOperacionesQueryContext interno) : IOperacionesQueryContext
    {
        public IQueryable<AsignacionOperacion> AsignacionesOperacion => interno.AsignacionesOperacion;
        public IQueryable<AsignacionCartera> AsignacionesCartera =>
            throw new InvalidOperationException("la vía no debía leer la Asignación de Cartera");
        public IQueryable<Guid> TenantsSuspendidosIds => interno.TenantsSuspendidosIds;
        public IQueryable<DelegacionTenant> DelegacionesTenant => interno.DelegacionesTenant;
        public IQueryable<AsignacionOperacion> OperacionesInboundAmparadas => interno.OperacionesInboundAmparadas;
    }

    /// <summary>
    /// Una fila Inbound con una dimensión de ámbito que ya está en la base (escrita por SQL, por la ranura anterior o antes de
    /// Q25): el dominio no la construye (<c>OperacionInboundExternaUniversalTests</c>), así que se fija aquí la dimensión por
    /// reflexión, como la materializaría EF.
    /// </summary>
    private static AsignacionOperacion InboundConDimension(string dimension)
    {
        var operacion = Inbound();
        typeof(AsignacionResponsabilidad).GetProperty(dimension)!.SetValue(operacion, (Guid?)Guid.NewGuid());
        operacion.Ambito.EsUniversal.Should().BeFalse();
        return operacion;
    }

    public static TheoryData<string, string> PerfilesPorDimension()
    {
        var datos = new TheoryData<string, string>();
        foreach (var dimension in new[] { "AmbitoRelacionClienteId", "AmbitoCentroId", "AmbitoTrabajadorId", "AmbitoProyectoId" })
            foreach (var rol in new[] { "Administrador", "DireccionCae", "CoordinadorCae", "Consulta", "GestorCae" })
                datos.Add(dimension, rol);
        return datos;
    }

    /// <summary>
    /// Q25: la vía Inbound exige la operación del Tenant entero a todos los perfiles, también al Gestor CAE con su Asignación
    /// de Cartera vigente bajo ella. Antes de la PR-1 de Q25 el Gestor CAE sí abría la operación acotada con cartera.
    /// </summary>
    [Theory]
    [MemberData(nameof(PerfilesPorDimension))]
    public async Task Una_operacion_Inbound_con_dimension_de_ambito_no_abre_el_Tenant_TCE_a_ningun_perfil(string dimension, string rol)
    {
        var acotada = InboundConDimension(dimension);
        var contexto = new ConLineaInbound([acotada], [Cartera(acotada)], [TenantTce]);

        (await ElegirInbound(contexto, rol)).Should().BeNull();
        (await Revalidar(contexto, acotada.Id, rol)).Should().BeNull();
        (await TenantsBeneficiariosAutorizados.SigueAutorizadoPorOperacionAsync(
            contexto, SinDelegaciones, Usuario, OperadorCaeExterno, TenantTce, acotada.Id, rol, Ahora, default)).Should().BeFalse();
    }

    /// <summary>
    /// Control del anterior: la misma persona, con la misma cartera, abre la operación Inbound del Tenant entero. Si el filtro de
    /// ámbito cerrara también la universal, el test de arriba pasaría sin probar nada.
    /// </summary>
    [Theory]
    [InlineData("Administrador")]
    [InlineData("GestorCae")]
    public async Task Con_una_acotada_y_una_del_Tenant_entero_solo_autoriza_la_del_Tenant_entero(string rol)
    {
        var acotada = InboundConDimension("AmbitoRelacionClienteId");
        var entera = Inbound();
        var contexto = new ConLineaInbound([acotada, entera], [Cartera(acotada), Cartera(entera)], [TenantTce]);

        (await ElegirInbound(contexto, rol)).Should().Be(entera.Id);
        TenantsBeneficiariosAutorizados.OperacionesInboundQueAutorizan(contexto, Usuario, OperadorCaeExterno, rol, Ahora)
            .Select(o => o.Id).Should().Equal(entera.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Cliente")]
    [InlineData("SoporteLectura")]
    public async Task Otro_perfil_o_ninguno_no_abre_ninguna_operacion_Inbound(string? rol)
    {
        var operacion = Inbound();
        var contexto = new ConLineaInbound([operacion], [Cartera(operacion)], [TenantTce]);

        (await ElegirInbound(contexto, rol)).Should().BeNull();
        (await Revalidar(contexto, operacion.Id, rol)).Should().BeNull();
    }

    /// <summary>
    /// Revocación: cerrar la Asignación de Operación Inbound, que venza o que venza la línea Inbound del Tenant TCE la quita a
    /// todo el equipo del Operador CAE a la vez, también al Gestor CAE que conserva su Asignación de Cartera vigente (Q25,
    /// opción B: la cartera no sostiene nada por sí sola).
    /// </summary>
    [Theory]
    [InlineData("Administrador")]
    [InlineData("GestorCae")]
    public async Task Cerrar_la_operacion_Inbound_o_vencer_la_linea_la_revoca(string rol)
    {
        // La cartera se cuelga antes de cerrar la operación: el dominio no admite colgarla de una cerrada.
        var abierta = Inbound();
        var carteraDeLaCerrada = Cartera(abierta);
        var cerrada = ConEstado(abierta, EstadoAsignacion.Cerrada);
        var caducada = Inbound(hasta: Ahora.AddMinutes(-1));
        var contexto = new ConLineaInbound([cerrada, caducada], [carteraDeLaCerrada, Cartera(caducada)], [TenantTce]);

        (await ElegirInbound(contexto, rol)).Should().BeNull();
        (await Revalidar(contexto, cerrada.Id, rol)).Should().BeNull();
        (await Revalidar(contexto, caducada.Id, rol)).Should().BeNull();

        var vigente = Inbound();
        var sinLinea = new ConLineaInbound([vigente], [Cartera(vigente)], conLinea: []);
        (await ElegirInbound(sinLinea, rol)).Should().BeNull();
        (await Revalidar(sinLinea, vigente.Id, rol)).Should().BeNull();
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("GestorCae")]
    public async Task La_operacion_Inbound_de_otro_Operador_CAE_no_autoriza_a_esta_organizacion(string rol)
    {
        var deOtro = Inbound(operador: Guid.NewGuid());
        var contexto = new ConLineaInbound([deOtro], [Cartera(deOtro)], [TenantTce]);

        (await ElegirInbound(contexto, rol)).Should().BeNull();
        (await Revalidar(contexto, deOtro.Id, rol)).Should().BeNull();
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("GestorCae")]
    public async Task Ni_el_Tenant_TCE_suspendido_ni_el_Operador_CAE_suspendido_se_abren_con_papel_Inbound(string rol)
    {
        var operacion = Inbound();

        (await ElegirInbound(new ConLineaInbound([operacion], [], [TenantTce], suspendidos: [TenantTce]), rol))
            .Should().BeNull();
        (await ElegirInbound(new ConLineaInbound([operacion], [], [TenantTce], suspendidos: [OperadorCaeExterno]), rol))
            .Should().BeNull();
    }

    [Fact]
    public async Task La_raiz_y_las_operaciones_internas_Inbound_no_abren_ningun_contexto_delegado()
    {
        var ahora = Ahora;
        var raiz = ConEstado(AsignacionOperacion.Raiz(OperadorCaeExterno, ServicioCae.Inbound, ahora.AddDays(-5), ahora),
            EstadoAsignacion.Vigente);
        var cartera = ConEstado(AsignacionCartera.Interna(
            raiz, Usuario, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora), EstadoAsignacion.Vigente);
        var contexto = new ConLineaInbound([raiz], [cartera], [OperadorCaeExterno]);

        (await TenantsBeneficiariosAutorizados.OperacionInboundQueAutorizaAsync(
            contexto, Usuario, OperadorCaeExterno, OperadorCaeExterno, "Administrador", Ahora, default)).Should().BeNull();
        TenantsBeneficiariosAutorizados.OperacionesInboundQueAutorizan(contexto, Usuario, OperadorCaeExterno, "GestorCae", Ahora)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Una_operacion_Inbound_no_autoriza_por_la_via_de_Outbound_ni_una_Outbound_por_la_de_Inbound()
    {
        var inbound = Inbound();
        var outbound = ConEstado(AsignacionOperacion.Externa(
            TenantTce, OperadorCaeExterno, ServicioCae.Outbound, AmbitoAsignacion.Universal, Ahora.AddDays(-30), null, Ahora),
            EstadoAsignacion.Vigente);
        // Con la línea Inbound del Tenant TCE vigente y sin ninguna DelegacionTenant del par.
        var contexto = new ConLineaInbound([inbound, outbound], [], [TenantTce]);

        (await TenantsBeneficiariosAutorizados.OperacionQueAutorizaAsync(
            contexto, SinDelegaciones, Usuario, OperadorCaeExterno, TenantTce, "Administrador", Ahora, default))
            .Should().BeNull("la vía de Outbound sigue exigiendo su DelegacionTenant de origen, y la Inbound no cuenta en ella");
        (await ElegirInbound(contexto, "Administrador")).Should().Be(inbound.Id, "la Outbound no entra en la vía Inbound");
        (await Revalidar(contexto, outbound.Id, "Administrador")).Should().BeNull();
    }

    [Fact]
    public async Task Con_las_dos_operaciones_cada_una_revalida_con_su_propio_papel()
    {
        var inbound = Inbound();
        var outbound = ConEstado(AsignacionOperacion.Externa(
            TenantTce, OperadorCaeExterno, ServicioCae.Outbound, AmbitoAsignacion.Universal, Ahora.AddDays(-30), null, Ahora),
            EstadoAsignacion.Vigente);
        // OperacionesEnMemoria ampara por defecto cada operación externa con una DelegacionTenant de su par.
        var outboundAmparada = new OperacionesEnMemoria([inbound, outbound], []);
        var contexto = new ConLineaInboundSobre(outboundAmparada, [TenantTce]);
        var delegacion = DelegacionesEnMemoria.VigentesDe(outboundAmparada);

        (await TenantsBeneficiariosAutorizados.ServicioQueAutorizaLaOperacionAsync(
            contexto, delegacion, Usuario, OperadorCaeExterno, TenantTce, outbound.Id, "Administrador", Ahora, default))
            .Should().Be(ServicioCae.Outbound);
        (await TenantsBeneficiariosAutorizados.ServicioQueAutorizaLaOperacionAsync(
            contexto, delegacion, Usuario, OperadorCaeExterno, TenantTce, inbound.Id, "Administrador", Ahora, default))
            .Should().Be(ServicioCae.Inbound);
        (await TenantsBeneficiariosAutorizados.OperacionQueAutorizaAsync(
            contexto, delegacion, Usuario, OperadorCaeExterno, TenantTce, "Administrador", Ahora, default))
            .Should().Be(outbound.Id, "sin pedir Inbound, el selector sigue eligiendo la Outbound");
    }

    /// <summary>Un catálogo cualquiera con la línea Inbound vigente en <paramref name="conLinea"/>.</summary>
    private sealed class ConLineaInboundSobre(IOperacionesQueryContext interno, IEnumerable<Guid> conLinea) : IOperacionesQueryContext
    {
        private readonly HashSet<Guid> _conLinea = conLinea.ToHashSet();
        public IQueryable<AsignacionOperacion> AsignacionesOperacion => interno.AsignacionesOperacion;
        public IQueryable<AsignacionCartera> AsignacionesCartera => interno.AsignacionesCartera;
        public IQueryable<Guid> TenantsSuspendidosIds => interno.TenantsSuspendidosIds;
        public IQueryable<DelegacionTenant> DelegacionesTenant => interno.DelegacionesTenant;
        public IQueryable<AsignacionOperacion> OperacionesInboundAmparadas =>
            AsignacionesOperacion.Where(o => o.Servicio == ServicioCae.Inbound && _conLinea.Contains(o.PropietarioTenantId));
    }
}
