using System.Collections;
using System.Linq.Expressions;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Query;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// B-02a, segunda revisión de Codex: ningún lector ni escritor de cartera, de marca de principal o de fila
/// heredada de Operador Delegado reacciona ante una Asignación de Operación de un servicio distinto de
/// Outbound. La fila heredada abre Outbound por sí sola (vía heredada de <c>TenantsBeneficiariosAutorizados</c>),
/// así que una cartera Inbound no puede emitirla (relevo), sostenerla (retirada), contar como cartera viva del
/// Operador CAE externo (guarda de revocación de <c>EquipoDelOperadorCaeExterno</c>) ni dejar a un Tenant
/// propietario «ya en cartera».
///
/// <para>
/// Lógica de las consultas, no RLS: el contexto sirve cada conjunto desde memoria (LINQ a objetos), con el
/// proveedor SQLite solo para que el seguimiento de cambios exista. La RLS de estos catálogos la cubren las
/// pruebas de integración (<c>ExpiracionAsignacionesBajoRlsTests</c>, <c>PrincipalDeCarteraBajoRuntimeTests</c>).
/// </para>
/// </summary>
public class CarteraYFilaHeredadaSoloOutboundTests
{
    private static readonly DateTime Ahora = DateTime.UtcNow;
    private static readonly DateTime Desde = Ahora.AddDays(-1);

    private readonly Tenant _operador = new("Operador CAE externo", PerfilVocabularioTenant.Consultora);
    private readonly Tenant _propietario = new("Tenant propietario con Outbound e Inbound");
    private readonly Guid _gestor = Guid.NewGuid();

    private AsignacionOperacion Operacion(Tenant propietario, ServicioCae servicio) =>
        AsignacionOperacion.Externa(propietario.Id, _operador.Id, servicio, AmbitoAsignacion.Universal, Desde, null, Desde);

    /// <summary>
    /// Una DelegacionTenant de Operador CAE externo por par, fijada como origen de cada operación: los lectores de
    /// alcance exigen la delegación concreta de la que nació la operación (AmparoDeOrigen).
    /// </summary>
    private static DelegacionTenant[] Amparar(params AsignacionOperacion[] operaciones) =>
        operaciones.GroupBy(o => (o.OperadorTenantId, o.PropietarioTenantId)).Select(par =>
        {
            var delegacion = new DelegacionTenant(par.Key.OperadorTenantId, par.Key.PropietarioTenantId);
            foreach (var operacion in par) operacion.FijarOrigen(delegacion);
            return delegacion;
        }).ToArray();

    /// <summary>
    /// Como <see cref="Amparar"/>, pero las operaciones del par de <paramref name="vinculo"/> nacen de esa delegación
    /// concreta (la que el test ya usa para sus filas heredadas); las de otros pares, de una delegación propia. Las
    /// internas y las que ya tienen origen se dejan como están.
    /// </summary>
    private static DelegacionTenant[] AmpararCon(DelegacionTenant vinculo, params AsignacionOperacion[] operaciones)
    {
        var externas = operaciones.Where(o => !o.EsOperacionInterna && o.OrigenId is null).ToArray();
        var delPar = externas.Where(o =>
            o.OperadorTenantId == vinculo.TenantConsultoraId && o.PropietarioTenantId == vinculo.TenantClienteId).ToArray();
        foreach (var operacion in delPar) operacion.FijarOrigen(vinculo);
        return [vinculo, .. Amparar(externas.Except(delPar).ToArray())];
    }

    private static AsignacionCartera Cartera(AsignacionOperacion operacion, Guid usuario, string rol = Roles.GestorCae) =>
        AsignacionCartera.Externa(operacion, usuario, rol, AmbitoAsignacion.Universal, Desde, null, Desde);

    /// <summary>Hallazgo 1: la marca de principal bajo una operación Inbound no se lista, no se apaga ni se releva.</summary>
    [Fact]
    public async Task La_marca_de_principal_bajo_una_operacion_Inbound_no_se_lista_no_se_apaga_ni_se_releva()
    {
        var conOutbound = new Tenant("Tenant propietario de control, Outbound");
        var sinPrincipal = new Tenant("Tenant propietario con Inbound sin principal");
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var outbound = Operacion(conOutbound, ServicioCae.Outbound);
        var inboundSinPrincipal = Operacion(sinPrincipal, ServicioCae.Inbound);
        var principalInbound = Cartera(inbound, _gestor);
        principalInbound.DesignarPrincipal();
        var principalOutbound = Cartera(outbound, _gestor);
        principalOutbound.DesignarPrincipal();
        var coordinador = Guid.NewGuid();
        var delCoordinador = Cartera(inboundSinPrincipal, coordinador, Roles.CoordinadorCae);

        await using var db = new ContextoEnMemoria()
            .Con(inbound, outbound, inboundSinPrincipal)
            .Con(principalInbound, principalOutbound, delCoordinador)
            .Con(_operador, _propietario, conOutbound, sinPrincipal)
            .Con(Amparar(inbound, outbound, inboundSinPrincipal));
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        (await catalogo.ObtenerOperacionesDondeEsPrincipalAsync(_operador.Id, _gestor))
            .Should().ContainSingle("la cartera principal bajo la operación Inbound no es una principal de Outbound")
            .Which.AsignacionOperacionId.Should().Be(outbound.Id);

        (await catalogo.ApagarPrincipalAsync(_operador.Id, inbound.Id, _gestor)).Should().BeFalse();
        principalInbound.EsPrincipal.Should().BeTrue("apagar desde Outbound no toca la marca de Inbound");

        (await catalogo.RelevarPrincipalAsync(sinPrincipal.Id, _operador.Id, inboundSinPrincipal.Id, coordinador))
            .Should().Be(ResultadoRelevoPrincipal.SinRelevo,
                "el relevo sobre una operación Inbound emitiría o marcaría una cartera que abre Outbound por la fila heredada");
        delCoordinador.EsPrincipal.Should().BeFalse();
        (await catalogo.EncenderPrincipalAsync(_operador.Id, inboundSinPrincipal.Id, coordinador)).Should().BeFalse();
        delCoordinador.EsPrincipal.Should().BeFalse();

        (await catalogo.ApagarPrincipalAsync(_operador.Id, outbound.Id, _gestor)).Should().BeTrue("control: en Outbound sí");
    }

    /// <summary>
    /// El principal no puede tener un acceso con fecha de fin (decisión de Chris del 2026-12-25): ni la designación
    /// ni el relevo automático lo marcan, no le alargan el acceso y no le emiten otra cartera al lado.
    /// </summary>
    [Fact]
    public async Task Una_cartera_con_fecha_de_fin_no_recibe_la_marca_ni_por_designacion_ni_por_relevo()
    {
        var operacion = Operacion(_propietario, ServicioCae.Outbound);
        var hasta = Ahora.AddDays(10);
        var temporal = AsignacionCartera.Externa(
            operacion, _gestor, Roles.CoordinadorCae, AmbitoAsignacion.Universal, Desde, hasta, Desde);
        var otra = Guid.NewGuid();
        var sinFecha = Cartera(operacion, otra);

        await using var db = new ContextoEnMemoria()
            .Con(operacion)
            .Con(temporal, sinFecha)
            .Con(_operador, _propietario)
            .Con(Amparar(operacion))
            .Con<AsignacionOperadorDelegado>();
        var catalogo = new CatalogoIncorporacionCartera(db, new UsuarioDeVegaDePrueba());

        (await catalogo.EncenderPrincipalAsync(_operador.Id, operacion.Id, _gestor)).Should().BeFalse();
        (await catalogo.RelevarPrincipalAsync(_propietario.Id, _operador.Id, operacion.Id, _gestor))
            .Should().Be(ResultadoRelevoPrincipal.SinRelevo);
        temporal.EsPrincipal.Should().BeFalse();
        temporal.VigenciaHasta.Should().Be(hasta);
        db.De<AsignacionCartera>().Agregados.Should().BeEmpty();

        (await catalogo.EncenderPrincipalAsync(_operador.Id, operacion.Id, otra)).Should().BeTrue("control: sin fecha de fin sí");
        sinFecha.EsPrincipal.Should().BeTrue();
    }

    /// <summary>
    /// Hallazgo 1, camino de emisión: un Coordinador CAE sin ninguna cartera bajo la operación Inbound no recibe una
    /// cartera emitida ni la fila heredada que la acompaña.
    /// </summary>
    [Fact]
    public async Task El_relevo_no_emite_cartera_ni_fila_heredada_bajo_una_operacion_Inbound()
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var coordinador = Guid.NewGuid();

        await using var db = new ContextoEnMemoria()
            .Con(inbound)
            .Con<AsignacionCartera>()
            .Con(_operador, _propietario)
            .Con(Amparar(inbound))
            .Con<AsignacionOperadorDelegado>();
        // Con usuario actual: sin el filtro de servicio, el relevo llega a emitir y lo pide para el actor.
        var catalogo = new CatalogoIncorporacionCartera(db, new UsuarioDeVegaDePrueba());

        (await catalogo.RelevarPrincipalAsync(_propietario.Id, _operador.Id, inbound.Id, coordinador))
            .Should().Be(ResultadoRelevoPrincipal.SinRelevo, "la cartera emitida bajo Inbound llevaría una fila heredada que abre Outbound");
        db.De<AsignacionCartera>().Agregados.Should().BeEmpty();
        db.De<AsignacionOperadorDelegado>().Agregados.Should().BeEmpty();
    }

    /// <summary>
    /// Retiradas por Id (solicitud revocada y apoyo terminado): ante una cartera bajo una operación Inbound fallan
    /// cerrado antes de cerrar la cartera o de borrar la fila heredada.
    /// </summary>
    [Fact]
    public async Task Las_retiradas_por_Id_fallan_cerrado_ante_una_operacion_Inbound()
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var vinculo = new DelegacionTenant(_operador.Id, _propietario.Id);
        var carteraSolicitud = Cartera(inbound, _gestor);
        var filaSolicitud = new AsignacionOperadorDelegado(vinculo.Id, _gestor, Roles.GestorCae);
        var solicitud = SolicitudIncorporacionCartera.Crear(inbound, _gestor, "Me incorporo", Desde);
        solicitud.Aceptar(Guid.NewGuid(), carteraSolicitud, filaSolicitud.Id, Ahora);
        var apoyado = Guid.NewGuid();
        var carteraApoyo = Cartera(inbound, apoyado);
        var propuesta = PropuestaApoyoCartera.Crear(inbound, _gestor, apoyado, null, Desde);
        propuesta.Aceptar(apoyado, carteraApoyo, null, Ahora);
        var carteraControl = Cartera(outbound, _gestor);
        var solicitudControl = SolicitudIncorporacionCartera.Crear(outbound, _gestor, "Me incorporo", Desde);
        solicitudControl.Aceptar(Guid.NewGuid(), carteraControl, null, Ahora);

        await using var db = new ContextoEnMemoria()
            .Con(inbound, outbound)
            .Con(carteraSolicitud, carteraApoyo, carteraControl)
            .Con(_operador, _propietario)
            .Con(AmpararCon(vinculo, inbound, outbound))
            .Con(filaSolicitud);
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        await catalogo.Invoking(c => c.RetirarAsync(solicitud)).Should().ThrowAsync<InvalidOperationException>();
        await catalogo.Invoking(c => c.RetirarCarteraDeApoyoAsync(propuesta, _gestor, exigirProponentePrincipal: false))
            .Should().ThrowAsync<InvalidOperationException>();
        carteraSolicitud.Estado.Should().Be(EstadoAsignacion.Vigente);
        carteraApoyo.Estado.Should().Be(EstadoAsignacion.Vigente);
        db.De<AsignacionOperadorDelegado>().Retirados.Should().BeEmpty();

        await catalogo.RetirarAsync(solicitudControl);
        carteraControl.Estado.Should().Be(EstadoAsignacion.Cerrada, "control: la de Outbound se retira");
    }

    /// <summary>
    /// Medio previo de la PR #2215: la comprobación del servicio va antes de cualquier transición. Si la cartera de
    /// apoyo de una propuesta bajo una operación Inbound ya estaba cerrada, o no está, la retirada falla cerrado y la
    /// propuesta sigue aceptada. Antes la propuesta se daba por terminada sin comprobar nada, y el Command guardaba.
    /// </summary>
    [Theory]
    [InlineData("cartera cerrada", false)]
    [InlineData("cartera cerrada", true)]
    [InlineData("sin cartera", false)]
    [InlineData("sin cartera", true)]
    public async Task Retirar_un_apoyo_Inbound_cuya_cartera_ya_no_esta_falla_cerrado_sin_terminar_la_propuesta(
        string caso, bool exigirProponentePrincipal)
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var apoyado = Guid.NewGuid();
        var carteraInbound = Cartera(inbound, apoyado);
        var propuestaInbound = PropuestaApoyoCartera.Crear(inbound, _gestor, apoyado, null, Desde);
        propuestaInbound.Aceptar(apoyado, carteraInbound, null, Ahora);
        var carteraOutbound = Cartera(outbound, apoyado);
        var propuestaOutbound = PropuestaApoyoCartera.Crear(outbound, _gestor, apoyado, null, Desde);
        propuestaOutbound.Aceptar(apoyado, carteraOutbound, null, Ahora);
        carteraInbound.Cerrar(MotivoCierreAsignacion.Expirada, Ahora);
        carteraOutbound.Cerrar(MotivoCierreAsignacion.Expirada, Ahora);
        AsignacionCartera[] carteras = caso == "sin cartera" ? [] : [carteraInbound, carteraOutbound];

        await using var db = new ContextoEnMemoria()
            .Con(inbound, outbound)
            .Con(carteras)
            .Con(_operador, _propietario)
            .Con(Amparar(inbound, outbound));
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        await catalogo.Invoking(c => c.RetirarCarteraDeApoyoAsync(propuestaInbound, _gestor, exigirProponentePrincipal))
            .Should().ThrowAsync<InvalidOperationException>("la propuesta de una operación Inbound no se toca desde Outbound");
        propuestaInbound.Estado.Should().Be(EstadoPropuestaApoyoCartera.Aceptada, "falla antes de dar la propuesta por terminada");

        (await catalogo.RetirarCarteraDeApoyoAsync(propuestaOutbound, _gestor, exigirProponentePrincipal))
            .Should().Be(ResultadoRetiradaApoyo.YaEstabaCerrada, "control: la de Outbound se pone al día");
        propuestaOutbound.Estado.Should().Be(EstadoPropuestaApoyoCartera.Terminada);
    }

    /// <summary>
    /// La misma guarda cuando la fila de la cartera de apoyo cuelga de una operación distinta de la de su propuesta
    /// (estado que el dominio no deja crear, <see cref="PropuestaApoyoCartera.Aceptar"/>; se fabrica con la fila
    /// divergida): si esa operación es Inbound, la retirada falla cerrado y la cartera sigue vigente.
    /// </summary>
    [Fact]
    public async Task Retirar_un_apoyo_cuya_cartera_cuelga_de_una_operacion_Inbound_falla_cerrado()
    {
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var apoyado = Guid.NewGuid();
        var carteraApoyo = Cartera(outbound, apoyado);
        var propuesta = PropuestaApoyoCartera.Crear(outbound, _gestor, apoyado, null, Desde);
        propuesta.Aceptar(apoyado, carteraApoyo, null, Ahora);
        typeof(AsignacionCartera).GetProperty(nameof(AsignacionCartera.AsignacionOperacionId))!.SetValue(carteraApoyo, inbound.Id);

        await using var db = new ContextoEnMemoria()
            .Con(outbound, inbound)
            .Con(carteraApoyo)
            .Con(propuesta)
            .Con(_operador, _propietario)
            .Con(Amparar(outbound, inbound));
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        await catalogo.Invoking(c => c.RetirarCarteraDeApoyoAsync(propuesta, Guid.NewGuid(), exigirProponentePrincipal: false))
            .Should().ThrowAsync<InvalidOperationException>("la cartera de una operación Inbound no se cierra desde Outbound");
        carteraApoyo.Estado.Should().Be(EstadoAsignacion.Vigente);
        propuesta.Estado.Should().Be(EstadoPropuestaApoyoCartera.Aceptada);
    }

    /// <summary>
    /// Medio previo de la PR #2215: quien retira lo que concedió lo hace con su marca de principal, y esa marca solo
    /// autoriza bajo una operación Outbound vigente en estado y en fechas y amparada por su origen, como al proponer
    /// el apoyo. Bajo una operación caducada (aún sin cerrar por el job), suspendida, cerrada o sin origen, la
    /// retirada devuelve <see cref="ResultadoRetiradaApoyo.ProponenteYaNoEsPrincipal"/> sin tocar la cartera ni la
    /// propuesta. Desasignarse y revocar no dependen de la marca y siguen pudiendo retirarla.
    /// </summary>
    [Theory]
    [InlineData("vigente", true)]
    [InlineData("caducada", false)]
    [InlineData("suspendida", false)]
    [InlineData("cerrada", false)]
    [InlineData("sin origen", false)]
    public async Task Solo_el_principal_de_una_operacion_Outbound_que_autoriza_retira_lo_que_concedio(
        string caso, bool retira)
    {
        var operacion = caso == "caducada"
            ? AsignacionOperacion.Externa(
                _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal, Desde, Ahora.AddMinutes(-5), Desde)
            : Operacion(_propietario, ServicioCae.Outbound);
        var principal = Cartera(operacion, _gestor);
        principal.DesignarPrincipal();
        var apoyado = Guid.NewGuid();
        var carteraApoyo = Cartera(operacion, apoyado);
        var propuesta = PropuestaApoyoCartera.Crear(operacion, _gestor, apoyado, null, Desde);
        propuesta.Aceptar(apoyado, carteraApoyo, null, Ahora);
        if (caso == "suspendida") operacion.Suspender();
        // Cerrada con fecha de fin futura: solo el estado la excluye, no la guarda de fecha.
        if (caso == "cerrada") operacion.Cerrar(MotivoCierreAsignacion.Revocada, Ahora.AddDays(1));
        DelegacionTenant[] origenes = caso == "sin origen" ? [] : Amparar(operacion);

        await using var db = new ContextoEnMemoria()
            .Con(operacion)
            .Con(principal, carteraApoyo)
            .Con(propuesta)
            .Con(_operador, _propietario)
            .Con(origenes);
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        var resultado = await catalogo.RetirarCarteraDeApoyoAsync(propuesta, _gestor, exigirProponentePrincipal: true);

        if (retira)
        {
            resultado.Should().Be(ResultadoRetiradaApoyo.Retirada, "control: el principal de una operación que autoriza retira lo concedido");
            carteraApoyo.Estado.Should().Be(EstadoAsignacion.Cerrada);
            propuesta.Estado.Should().Be(EstadoPropuestaApoyoCartera.Terminada);
            return;
        }

        resultado.Should().Be(ResultadoRetiradaApoyo.ProponenteYaNoEsPrincipal,
            $"la marca bajo una operación {caso} no autoriza a retirar lo concedido");
        carteraApoyo.Estado.Should().Be(EstadoAsignacion.Vigente, "falla cerrado sin cerrar la cartera de apoyo");
        propuesta.Estado.Should().Be(EstadoPropuestaApoyoCartera.Aceptada, "ni da la propuesta por terminada");

        (await catalogo.RetirarCarteraDeApoyoAsync(propuesta, Guid.NewGuid(), exigirProponentePrincipal: false))
            .Should().Be(ResultadoRetiradaApoyo.Retirada, "desasignarse o revocar quitan lo que ya no autoriza: mirada base");
        carteraApoyo.Estado.Should().Be(EstadoAsignacion.Cerrada);
    }

    /// <summary>
    /// Hallazgo 2: una cartera solo Inbound no es cartera viva del Operador CAE externo. Es la lista con la que
    /// <c>EquipoDelOperadorCaeExterno</c> decide si un Gestor CAE puede revocar el acceso de Outbound.
    /// </summary>
    [Fact]
    public async Task Una_cartera_solo_Inbound_no_es_cartera_viva_del_Operador_CAE_externo()
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var conOutbound = new Tenant("Tenant propietario de control, Outbound");
        var outbound = Operacion(conOutbound, ServicioCae.Outbound);
        var otroGestor = Guid.NewGuid();

        await using var db = new ContextoEnMemoria()
            .Con(inbound, outbound)
            .Con(Cartera(inbound, _gestor), Cartera(outbound, otroGestor))
            .Con(_operador, _propietario, conOutbound)
            .Con(Amparar(inbound, outbound));
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        var vivas = await catalogo.ObtenerCarterasVivasAsync(_operador.Id, null);

        vivas.Select(c => (c.UsuarioId, c.PropietarioTenantId)).Should().Equal((otroGestor, conOutbound.Id));
        (await catalogo.ObtenerCarterasVivasAsync(_operador.Id, _propietario.Id)).Should().BeEmpty(
            "con una cartera solo Inbound el Gestor CAE no supera la guarda de revocación de Outbound");
    }

    /// <summary>
    /// Media 4 de la ronda 1 de Codex en la PR #2237: el catálogo solo da por vigente, para incorporar, aceptar una
    /// solicitud o una propuesta y emitir una fila heredada, la operación amparada por la DelegacionTenant concreta de la
    /// que nació (<see cref="CaeManager.Application.Operaciones.AmparoDeOrigen"/>), y solo sus carteras autorizan. Sin
    /// origen, con el origen revocado (aunque otra delegación del par siga activa) o revocado y reactivado, la operación
    /// sigue figurando Vigente en estado y fechas, y sin el amparo se habría aceptado como base.
    /// </summary>
    [Theory]
    [InlineData("amparada", true)]
    [InlineData("sin origen", false)]
    [InlineData("origen revocado", false)]
    [InlineData("revocada y reactivada", false)]
    public async Task Solo_la_operacion_amparada_por_su_origen_es_base_del_catalogo_y_sus_carteras_autorizan(
        string caso, bool autoriza)
    {
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var origen = new DelegacionTenant(_operador.Id, _propietario.Id);
        var otraDelPar = new DelegacionTenant(_operador.Id, _propietario.Id);
        if (caso != "sin origen") outbound.FijarOrigen(origen);
        if (caso is "origen revocado" or "revocada y reactivada") origen.Desactivar();
        if (caso == "revocada y reactivada") origen.Reactivar();
        outbound.Estado.Should().Be(EstadoAsignacion.Vigente, "precondición: la operación sigue figurando vigente");

        await using var db = new ContextoEnMemoria()
            .Con(outbound)
            .Con(Cartera(outbound, _gestor))
            .Con(_operador, _propietario)
            .Con(origen, otraDelPar);
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        var base_ = await catalogo.ObtenerOperacionVigenteAsync(outbound.Id);
        var vivas = await catalogo.ObtenerCarterasVivasAsync(_operador.Id, _propietario.Id);

        if (autoriza)
        {
            base_.Should().BeSameAs(outbound, "control: vigente y amparada por su delegación de origen");
            vivas.Should().ContainSingle(c => c.UsuarioId == _gestor);
        }
        else
        {
            base_.Should().BeNull($"una operación {caso} no es base para incorporar, aceptar ni emitir una fila heredada");
            vivas.Should().BeEmpty($"una cartera bajo una operación {caso} no autoriza");
        }
    }

    /// <summary>
    /// Hallazgo 3: el listado y la retirada de la cartera de un Gestor CAE no ven la Inbound, y una cartera Inbound
    /// no deja al Tenant propietario «ya en cartera».
    /// </summary>
    [Fact]
    public async Task La_cartera_Inbound_no_se_lista_no_se_retira_ni_cuenta_como_ya_en_cartera()
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var carteraInbound = Cartera(inbound, _gestor);

        await using var db = new ContextoEnMemoria()
            .Con(inbound, outbound)
            .Con(carteraInbound)
            .Con(_operador, _propietario)
            .Con(Amparar(inbound, outbound));
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        (await catalogo.ObtenerCarteraUniversalAsync(_operador.Id, _gestor)).Should().BeEmpty();
        (await catalogo.RetirarCarteraUniversalAsync(_propietario.Id, _operador.Id, _gestor, Guid.NewGuid()))
            .Should().BeFalse("retirar desde la gestión de Outbound no cierra la cartera Inbound");
        carteraInbound.Estado.Should().Be(EstadoAsignacion.Vigente);

        (await catalogo.ObtenerCandidatosAsync(_operador.Id, _gestor))
            .Should().ContainSingle("la cartera Inbound no deja al Tenant propietario ya en cartera de Outbound")
            .Which.AsignacionOperacionId.Should().Be(outbound.Id);

        (await catalogo.FiltrarCarterasVigentesAsync([carteraInbound.Id])).Should().BeEmpty();

        // La puerta de emisión de la solicitud y de la propuesta de apoyo: una operación Inbound no es vigente para emitir.
        (await catalogo.ObtenerOperacionVigenteAsync(inbound.Id)).Should().BeNull();
        (await catalogo.ObtenerOperacionVigenteAsync(outbound.Id)).Should().NotBeNull("control");
    }

    /// <summary>
    /// Hallazgo 3: al retirar la cartera Outbound, una cartera Inbound vigente del mismo Gestor CAE sobre el
    /// mismo Tenant propietario no mantiene viva la fila heredada, que abre Outbound por sí sola.
    /// </summary>
    [Fact]
    public async Task Una_cartera_Inbound_vigente_no_mantiene_viva_la_fila_heredada_al_retirar_la_Outbound()
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var carteraOutbound = Cartera(outbound, _gestor);
        var vinculo = new DelegacionTenant(_operador.Id, _propietario.Id);
        var fila = new AsignacionOperadorDelegado(vinculo.Id, _gestor, Roles.GestorCae);

        await using var db = new ContextoEnMemoria()
            .Con(inbound, outbound)
            .Con(carteraOutbound, Cartera(inbound, _gestor))
            .Con(_operador, _propietario)
            .Con(AmpararCon(vinculo, inbound, outbound))
            .Con(fila);
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        (await catalogo.RetirarCarteraUniversalAsync(_propietario.Id, _operador.Id, _gestor, Guid.NewGuid()))
            .Should().BeTrue();

        carteraOutbound.Estado.Should().Be(EstadoAsignacion.Cerrada, "control: la Outbound se retira");
        db.De<AsignacionOperadorDelegado>().Retirados.Should().Equal([fila],
            "sin cartera Outbound vigente la fila heredada sobra, aunque quede una cartera Inbound");
    }

    /// <summary>
    /// Tercera revisión de Codex: solo una cartera Outbound vigente <b>del mismo Operador CAE</b> sostiene la fila
    /// heredada. Caso válido: la otra cartera Outbound del mismo Operador CAE, bajo una operación acotada por Cliente
    /// empresarial, la conserva. Fallo cerrado: una cartera de otro Operador CAE sobre el mismo Tenant propietario
    /// (estado inválido, el usuario es del Tenant del Operador CAE de su cartera) o una Inbound no la conservan.
    /// </summary>
    [Fact]
    public async Task La_fila_heredada_solo_la_sostiene_otra_cartera_Outbound_vigente_del_mismo_Operador_CAE()
    {
        var otroOperador = new Tenant("Otro Operador CAE externo", PerfilVocabularioTenant.Consultora);
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var acotadaDelMismo = AsignacionOperacion.Externa(
            _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()), Desde, null, Desde);
        var deOtroOperador = AsignacionOperacion.Externa(
            _propietario.Id, otroOperador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()), Desde, null, Desde);
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var vinculo = new DelegacionTenant(_operador.Id, _propietario.Id);

        var conOtraDelMismo = Guid.NewGuid();
        var conOtraDeOtroOperador = Guid.NewGuid();
        var conOtraInbound = Guid.NewGuid();
        var cerradaDelMismo = Cartera(outbound, conOtraDelMismo);
        var cerradaDeOtroOperador = Cartera(outbound, conOtraDeOtroOperador);
        var cerradaInbound = Cartera(outbound, conOtraInbound);
        var filaDelMismo = new AsignacionOperadorDelegado(vinculo.Id, conOtraDelMismo, Roles.GestorCae);
        var filaDeOtroOperador = new AsignacionOperadorDelegado(vinculo.Id, conOtraDeOtroOperador, Roles.GestorCae);
        var filaInbound = new AsignacionOperadorDelegado(vinculo.Id, conOtraInbound, Roles.GestorCae);

        await using var db = new ContextoEnMemoria()
            .Con(outbound, acotadaDelMismo, deOtroOperador, inbound)
            .Con(
                cerradaDelMismo, Cartera(acotadaDelMismo, conOtraDelMismo),
                cerradaDeOtroOperador, Cartera(deOtroOperador, conOtraDeOtroOperador),
                cerradaInbound, Cartera(inbound, conOtraInbound))
            .Con(_operador, otroOperador, _propietario)
            .Con(AmpararCon(vinculo, outbound, acotadaDelMismo, deOtroOperador, inbound))
            .Con(filaDelMismo, filaDeOtroOperador, filaInbound);

        foreach (var (usuario, cerrada) in new[]
                 {
                     (conOtraDelMismo, cerradaDelMismo), (conOtraDeOtroOperador, cerradaDeOtroOperador), (conOtraInbound, cerradaInbound),
                 })
            await CatalogoIncorporacionCartera.RetirarFilaHeredadaSiSobraAsync(
                db, _propietario.Id, _operador.Id, usuario, [cerrada.Id], Ahora, CancellationToken.None);

        db.De<AsignacionOperadorDelegado>().Retirados.Should().Equal([filaDeOtroOperador, filaInbound],
            "solo la otra cartera Outbound del mismo Operador CAE sostiene la fila; ante una de otro Operador CAE o una "
            + "Inbound se falla cerrado y la fila se retira");
    }

    /// <summary>
    /// Tercera revisión de Codex (BAJA): la siembra del piloto Outbound cuelga la cartera y el Encargo de
    /// administración de la operación externa Outbound, y no falla si el mismo Operador CAE externo tiene además una
    /// operación Inbound vigente sobre el mismo Tenant propietario, ni una Outbound acotada por Cliente empresarial.
    /// </summary>
    [Fact]
    public async Task La_siembra_del_piloto_elige_la_operacion_Outbound_aunque_haya_una_Inbound_vigente()
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var outboundAcotada = AsignacionOperacion.Externa(
            _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()), Desde, null, Desde);
        var soloInbound = new Tenant("Tenant propietario solo con Inbound");
        var inboundSola = Operacion(soloInbound, ServicioCae.Inbound);

        await using var db = new ContextoEnMemoria().Con(inbound, outbound, outboundAcotada, inboundSola);

        (await PilotoOutboundSeeder.OperacionExternaOutboundVigenteAsync(db, _propietario.Id, _operador.Id, Ahora, CancellationToken.None))
            .Should().BeSameAs(outbound,
                "con Inbound, Outbound del Tenant entero y Outbound acotada vigentes la siembra no encuentra varias ni cuelga de otra");
        (await PilotoOutboundSeeder.OperacionExternaOutboundVigenteAsync(db, soloInbound.Id, _operador.Id, Ahora, CancellationToken.None))
            .Should().BeNull("una operación Inbound no es la operación externa del piloto Outbound");
    }

    /// <summary>
    /// Hallazgo 4: el directorio de /usuarios no pinta como alcance de Outbound una cartera bajo una operación Inbound.
    /// </summary>
    [Fact]
    public async Task El_directorio_no_cuenta_como_cartera_vigente_la_de_una_operacion_Inbound()
    {
        var inbound = Operacion(_propietario, ServicioCae.Inbound);
        var outboundDelMismo = Operacion(_propietario, ServicioCae.Outbound);
        var otroGestor = Guid.NewGuid();

        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        await using var db = new ContextoEnMemoria(tenant)
            .Con(inbound, outboundDelMismo)
            .Con(Cartera(inbound, _gestor), Cartera(outboundDelMismo, otroGestor))
            .Con(Amparar(inbound, outboundDelMismo))
            .ConUsuarios(
                new ApplicationUser { Id = _gestor, TenantId = _operador.Id },
                new ApplicationUser { Id = otroGestor, TenantId = _operador.Id });
        var directorio = new DirectorioUsuariosTenant(null!, db, tenant, new PuertaAccesoDatos(), db, null!);

        var carteras = await directorio.ObtenerCarterasVigentesAsync();

        carteras.Keys.Should().Equal([otroGestor], "la cartera bajo la operación Inbound no da alcance en Outbound");
    }

    /// <summary>
    /// Cuarta revisión de Codex (MEDIA 1): la otra cartera Outbound del mismo Operador CAE externo solo sostiene la
    /// fila heredada si su Asignación de Operación Outbound está vigente, en estado y en fechas. Una operación caducada
    /// por fecha (aún sin cerrar por el job), suspendida, programada o cerrada no la sostiene, aunque la cartera siga
    /// figurando vigente: se falla cerrado y la fila se retira. Y una cartera que sigue vigente pero ya pasó su fecha,
    /// que está suspendida o que no es del Tenant entero, tampoco.
    /// </summary>
    [Theory]
    [InlineData("vigente", false)]
    [InlineData("caducada", true)]
    [InlineData("suspendida", true)]
    [InlineData("programada", true)]
    [InlineData("cerrada", true)]
    [InlineData("cartera caducada", true)]
    [InlineData("cartera de un centro", true)]
    [InlineData("cartera suspendida", true)]
    [InlineData("cartera de un trabajador", true)]
    [InlineData("cartera de un proyecto", true)]
    // Revisión puente de la ronda 5 de la PR #2237: la otra operación figura vigente pero su DelegacionTenant de origen
    // ya no la ampara; sin el amparo en el join, su cartera sostendría la fila.
    [InlineData("otra sin origen", true)]
    [InlineData("otra con su origen revocado y reactivado", true)]
    public async Task La_otra_cartera_solo_sostiene_la_fila_si_ella_y_su_operacion_Outbound_estan_vigentes(
        string caso, bool seRetira)
    {
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var otra = caso switch
        {
            "caducada" => AsignacionOperacion.Externa(
                _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()),
                Desde, Ahora.AddMinutes(-5), Desde),
            "programada" => AsignacionOperacion.Externa(
                _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()),
                Ahora.AddDays(1), null, Ahora),
            _ => AsignacionOperacion.Externa(
                _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()),
                Desde, null, Desde),
        };
        var cerrada = Cartera(outbound, _gestor);
        var laOtra = caso switch
        {
            "cartera caducada" => AsignacionCartera.Externa(
                otra, _gestor, Roles.GestorCae, AmbitoAsignacion.Universal, Desde, Ahora.AddMinutes(-5), Desde),
            // Dimensión reservada sin uso: no concede nada, así que no puede sostener una fila que abre el Tenant entero.
            "cartera de un centro" => AsignacionCartera.Externa(
                otra, _gestor, Roles.GestorCae, new AmbitoAsignacion(CentroId: Guid.NewGuid()), Desde, null, Desde),
            "cartera de un trabajador" => AsignacionCartera.Externa(
                otra, _gestor, Roles.GestorCae, new AmbitoAsignacion(TrabajadorId: Guid.NewGuid()), Desde, null, Desde),
            "cartera de un proyecto" => AsignacionCartera.Externa(
                otra, _gestor, Roles.GestorCae, new AmbitoAsignacion(ProyectoId: Guid.NewGuid()), Desde, null, Desde),
            _ => Cartera(otra, _gestor),
        };
        if (caso == "suspendida") otra.Suspender();
        // Cerrada con fecha de fin futura: solo el estado la excluye, no la guarda de fecha.
        if (caso == "cerrada") otra.Cerrar(MotivoCierreAsignacion.Revocada, Ahora.AddDays(1));
        var vinculo = new DelegacionTenant(_operador.Id, _propietario.Id);
        var fila = new AsignacionOperadorDelegado(vinculo.Id, _gestor, Roles.GestorCae);

        if (caso == "cartera suspendida") laOtra.Suspender();
        else laOtra.Estado.Should().Be(EstadoAsignacion.Vigente, "precondición: la otra cartera sigue figurando vigente");

        DelegacionTenant[] delegaciones;
        if (caso == "otra sin origen")
        {
            delegaciones = AmpararCon(vinculo, outbound);
        }
        else if (caso == "otra con su origen revocado y reactivado")
        {
            var origenDeLaOtra = new DelegacionTenant(_operador.Id, _propietario.Id);
            otra.FijarOrigen(origenDeLaOtra);
            origenDeLaOtra.Desactivar();
            origenDeLaOtra.Reactivar();
            delegaciones = [.. AmpararCon(vinculo, outbound, otra), origenDeLaOtra];
        }
        else
        {
            delegaciones = AmpararCon(vinculo, outbound, otra);
        }

        if (caso.StartsWith("otra ", StringComparison.Ordinal))
            otra.Estado.Should().Be(EstadoAsignacion.Vigente, "precondición: solo el amparo la distingue");

        await using var db = new ContextoEnMemoria()
            .Con(outbound, otra)
            .Con(cerrada, laOtra)
            .Con(_operador, _propietario)
            .Con(delegaciones)
            .Con(fila);

        await CatalogoIncorporacionCartera.RetirarFilaHeredadaSiSobraAsync(
            db, _propietario.Id, _operador.Id, _gestor, [cerrada.Id], Ahora, CancellationToken.None);

        if (seRetira)
            db.De<AsignacionOperadorDelegado>().Retirados.Should().Equal([fila],
                $"una cartera bajo una operación {caso} no da acceso por la vía de Operación y no puede mantenerlo por la heredada");
        else
            db.De<AsignacionOperadorDelegado>().Retirados.Should().BeEmpty("control: la otra cartera y su operación están vigentes");
    }

    /// <summary>
    /// Cuarta revisión de Codex (MEDIA 2): revocar una solicitud aceptada borra su fila heredada por la regla
    /// compartida. Si al Gestor CAE le queda otra cartera Outbound vigente del mismo Operador CAE externo, bajo una
    /// operación vigente, la fila se conserva; si esa operación está suspendida, se retira. Y solo esa fila: no otra
    /// que tuviera por otra delegación.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revocar_una_solicitud_aceptada_conserva_la_fila_solo_si_queda_otra_cartera_Outbound_vigente(
        bool otraOperacionSuspendida)
    {
        var outbound = Operacion(_propietario, ServicioCae.Outbound);
        var acotada = AsignacionOperacion.Externa(
            _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()), Desde, null, Desde);
        var vinculo = new DelegacionTenant(_operador.Id, _propietario.Id);
        var vinculoAnterior = new DelegacionTenant(_operador.Id, _propietario.Id);
        var carteraSolicitud = Cartera(outbound, _gestor);
        var laOtra = Cartera(acotada, _gestor);
        if (otraOperacionSuspendida) acotada.Suspender();
        var filaSolicitud = new AsignacionOperadorDelegado(vinculo.Id, _gestor, Roles.GestorCae);
        var filaAnterior = new AsignacionOperadorDelegado(vinculoAnterior.Id, _gestor, Roles.GestorCae);
        var solicitud = SolicitudIncorporacionCartera.Crear(outbound, _gestor, "Me incorporo", Desde);
        solicitud.Aceptar(Guid.NewGuid(), carteraSolicitud, filaSolicitud.Id, Ahora);

        await using var db = new ContextoEnMemoria()
            .Con(outbound, acotada)
            .Con(carteraSolicitud, laOtra)
            .Con(_operador, _propietario)
            // Una sola llamada por tipo: Con sustituye el conjunto, y una segunda con vinculoAnterior dejaba fuera
            // a vinculo, la delegación de la fila de la solicitud y del origen de las dos operaciones.
            .Con(AmpararCon(vinculo, outbound, acotada).Append(vinculoAnterior).ToArray())
            .Con(filaSolicitud, filaAnterior);
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        await catalogo.RetirarAsync(solicitud);

        carteraSolicitud.Estado.Should().Be(EstadoAsignacion.Cerrada, "control: la cartera de la solicitud se cierra");
        if (otraOperacionSuspendida)
            db.De<AsignacionOperadorDelegado>().Retirados.Should().Equal([filaSolicitud],
                "la otra cartera cuelga de una operación suspendida: no sostiene la fila, y solo se borra la de la solicitud");
        else
            db.De<AsignacionOperadorDelegado>().Retirados.Should().BeEmpty(
                "le queda otra cartera Outbound vigente del mismo Operador CAE externo, que sigue necesitando la fila");
    }

    /// <summary>
    /// Sexta revisión de Codex (MEDIA): una cartera Outbound que sigue figurando vigente solo autoriza si su
    /// Asignación de Operación Outbound está vigente en estado y en fechas. Bajo una operación caducada por fecha
    /// (aún sin cerrar por el job), suspendida, programada, cerrada o activada antes de que empiece su vigencia, el
    /// Gestor CAE no aparece entre las carteras vivas con las que se autoriza y no supera la guarda de revocación
    /// de <see cref="EquipoDelOperadorCaeExterno"/>. Esa misma cartera sí se puede retirar: la mirada de retirada
    /// no exige la operación vigente, y quitar lo que ya no autoriza no puede quedar bloqueado.
    /// </summary>
    [Theory]
    [InlineData("vigente", true)]
    [InlineData("caducada", false)]
    [InlineData("suspendida", false)]
    [InlineData("programada", false)]
    [InlineData("cerrada", false)]
    [InlineData("vigente antes de empezar", false)]
    [InlineData("cartera vigente antes de empezar", false)]
    public async Task Solo_una_cartera_cuya_operacion_Outbound_sigue_vigente_autoriza_la_revocacion(
        string caso, bool autoriza)
    {
        var operacion = caso switch
        {
            "caducada" => AsignacionOperacion.Externa(
                _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal, Desde, Ahora.AddMinutes(-5), Desde),
            "programada" or "vigente antes de empezar" => AsignacionOperacion.Externa(
                _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal, Ahora.AddDays(1), null, Ahora),
            _ => Operacion(_propietario, ServicioCae.Outbound),
        };
        var cartera = caso == "cartera vigente antes de empezar"
            ? AsignacionCartera.Externa(operacion, _gestor, Roles.GestorCae, AmbitoAsignacion.Universal, Ahora.AddDays(1), null, Ahora)
            : Cartera(operacion, _gestor);
        // La cartera nace Programada con su inicio futuro; activarla a mano deja el estado que la guarda de fecha excluye.
        if (caso == "cartera vigente antes de empezar") cartera.Activar();
        cartera.DesignarPrincipal();
        if (caso == "suspendida") operacion.Suspender();
        // Cerrada con fecha de fin futura: solo el estado la excluye, no la guarda de fecha.
        if (caso == "cerrada") operacion.Cerrar(MotivoCierreAsignacion.Revocada, Ahora.AddDays(1));
        // Vigente en estado pero con la vigencia aún por empezar: solo la guarda de fecha de inicio la excluye.
        if (caso == "vigente antes de empezar") operacion.Activar();
        cartera.Estado.Should().Be(EstadoAsignacion.Vigente, "precondición: la cartera sigue figurando vigente");

        await using var db = new ContextoEnMemoria()
            .Con(operacion)
            .Con(cartera)
            .Con(_operador, _propietario)
            .Con(Amparar(operacion));
        var catalogo = new CatalogoIncorporacionCartera(db, null!);

        var vivas = await catalogo.ObtenerCarterasVivasAsync(_operador.Id, _propietario.Id);
        var puedeRevocar = await EquipoDelOperadorCaeExterno.PuedeAsync(
            _operador.Id, _propietario.Id, new GestorCaeEnSuOrigen(_gestor, _operador.Id), new CuentaActivaConSuRol(),
            catalogo, CancellationToken.None);

        if (autoriza)
        {
            vivas.Select(c => c.UsuarioId).Should().Equal([_gestor], "control: la cartera y su operación están vigentes");
            puedeRevocar.Should().BeTrue("control: con su cartera viva el Gestor CAE revoca la delegación");
        }
        else
        {
            vivas.Should().BeEmpty($"una cartera bajo una operación {caso} no da acceso por la vía de Operación ni autoriza en su nombre");
            puedeRevocar.Should().BeFalse($"con su única cartera bajo una operación {caso} el Gestor CAE no supera la guarda de revocación");
        }

        (await catalogo.ObtenerCarteraUniversalAsync(_operador.Id, _gestor)).Select(t => t.PropietarioTenantId)
            .Should().Equal([_propietario.Id], "la cartera que ya no autoriza sigue pudiéndose retirar");
    }

    /// <summary>Sesión de un Gestor CAE en el Tenant de su Operador CAE externo.</summary>
    private sealed class GestorCaeEnSuOrigen(Guid usuarioId, Guid origen) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Roles.GestorCae);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(Roles.GestorCae);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(origen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
    }

    /// <summary>Directorio en el que la cuenta está activa con el rol de su sesión: la guarda solo depende de la cartera.</summary>
    private sealed class CuentaActivaConSuRol : IDirectorioUsuariosService
    {
        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);
        public Task<bool> EsCuentaActivaConRolAsync(
            Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
            Guid tenantId, string rol, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    // ---------------------------------------------------------------- Infraestructura de la prueba

    /// <summary>
    /// Contexto con cada conjunto servido desde memoria. El proveedor SQLite no abre nunca la conexión: está
    /// para que existan el modelo y el seguimiento de cambios (<c>PrincipalDeOperacion</c> los consulta).
    /// </summary>
    private sealed class ContextoEnMemoria(TenantActualAmbiental? tenant = null) : CaeManagerDbContext(
        new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite("Data Source=:memory:").Options,
        new EphemeralDataProtectionProvider(),
        tenant ?? new TenantActualAmbiental())
    {
        private readonly Dictionary<Type, object> conjuntos = [];

        public ContextoEnMemoria Con<T>(params T[] datos) where T : class
        {
            conjuntos[typeof(T)] = new ConjuntoEnMemoria<T>(datos);
            return this;
        }

        public ContextoEnMemoria ConUsuarios(params ApplicationUser[] usuarios)
        {
            Users = new ConjuntoEnMemoria<ApplicationUser>(usuarios);
            return this;
        }

        public ConjuntoEnMemoria<T> De<T>() where T : class => (ConjuntoEnMemoria<T>)Set<T>();

        public override DbSet<TEntity> Set<TEntity>()
        {
            if (!conjuntos.TryGetValue(typeof(TEntity), out var conjunto))
                conjuntos[typeof(TEntity)] = conjunto = new ConjuntoEnMemoria<TEntity>([]);
            return (DbSet<TEntity>)conjunto;
        }
    }

    private sealed class ConjuntoEnMemoria<T>(IEnumerable<T> datos) : DbSet<T>, IQueryable<T>, IAsyncEnumerable<T> where T : class
    {
        private readonly IQueryable<T> consulta = new ConsultaAsincrona<T>(datos.ToList().AsQueryable());

        /// <summary>Lo que el código pidió borrar, en orden.</summary>
        public List<T> Retirados { get; } = [];

        public override Microsoft.EntityFrameworkCore.Metadata.IEntityType EntityType => throw new NotSupportedException();
        Type IQueryable.ElementType => typeof(T);
        Expression IQueryable.Expression => consulta.Expression;
        IQueryProvider IQueryable.Provider => consulta.Provider;
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => consulta.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => consulta.GetEnumerator();
        public override IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            ((IAsyncEnumerable<T>)consulta).GetAsyncEnumerator(cancellationToken);

        /// <summary>Lo que el código pidió añadir, en orden.</summary>
        public List<T> Agregados { get; } = [];

        public override EntityEntry<T> Add(T entity)
        {
            Agregados.Add(entity);
            return null!;
        }

        public override EntityEntry<T> Remove(T entity)
        {
            Retirados.Add(entity);
            return null!;
        }

        public override void RemoveRange(IEnumerable<T> entities) => Retirados.AddRange(entities);
        public override void RemoveRange(params T[] entities) => Retirados.AddRange(entities);
    }

    private sealed class ConsultaAsincrona<T>(IQueryable<T> interna) : IOrderedQueryable<T>, IAsyncEnumerable<T>
    {
        public Type ElementType => typeof(T);
        public Expression Expression => interna.Expression;
        public IQueryProvider Provider => new ProveedorAsincrono(interna.Provider);
        public IEnumerator<T> GetEnumerator() => interna.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) => new EnumeradorAsincrono<T>(GetEnumerator());
    }

    private sealed class ProveedorAsincrono(IQueryProvider interno) : IAsyncQueryProvider
    {
        public IQueryable CreateQuery(Expression expression) => throw new NotSupportedException();
        public IQueryable<TElement> CreateQuery<TElement>(Expression expression) => new ConsultaAsincrona<TElement>(interno.CreateQuery<TElement>(expression));
        public object? Execute(Expression expression) => interno.Execute(expression);
        public TResult Execute<TResult>(Expression expression) => interno.Execute<TResult>(expression);
        public TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default)
        {
            var tipoResultado = typeof(TResult).GetGenericArguments()[0];
            var resultado = interno.Execute(expression);
            return (TResult)typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipoResultado).Invoke(null, [resultado])!;
        }
    }

    private sealed class EnumeradorAsincrono<T>(IEnumerator<T> interno) : IAsyncEnumerator<T>
    {
        public T Current => interno.Current;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(interno.MoveNext());
        public ValueTask DisposeAsync() { interno.Dispose(); return ValueTask.CompletedTask; }
    }
}
