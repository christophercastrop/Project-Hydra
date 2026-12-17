using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.EvidenciasInbound;

public partial class VeredictosInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Informe_sombra_mide_desde_el_veredicto_incluso_sin_observaciones_en_el_periodo(bool antes)
    {
        var conPropuesta = Objeto();
        var abstencion = Objeto();
        var omitida = Objeto();
        await using (var propietario = Contexto(_tce.Id))
        {
            propietario.ObservacionesSombraInbound.AddRange(Observacion(conPropuesta),
                ObservacionSombraInbound.Crear(conPropuesta, new MetodoValidacionInbound("reglas-2"),
                    PropuestaValidacionInbound.Validar, MotivoCotejoSombra.Coincidencia, true),
                Observacion(abstencion, abstenerse: true));
            if (antes)
                propietario.ObservacionesSombraInbound.Add(Observacion(Objeto(), oculta: false));
            await propietario.SaveChangesAsync();
        }

        var inicio = DateTime.UtcNow;
        var casos = new Dictionary<Guid, Guid>();
        foreach (var original in new[] { conPropuesta, abstencion, omitida })
            casos.Add(original.DocumentoOrigenId, await RegistrarAsync(_gestora, original.DocumentoOrigenId, validar: true));
        var fin = DateTime.UtcNow;
        if (!antes)
        {
            await using var posterior = Contexto(_tce.Id);
            posterior.ObservacionesSombraInbound.Add(Observacion(Objeto(), oculta: false));
            await posterior.SaveChangesAsync();
        }
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            foreach (var (documento, id) in casos)
            {
                var evidencia = await EvidenciaDelVeredictoAsync(documento, _gestora);
                (await tce.VeredictosInbound.SingleAsync(v => v.Id == id)).Materializar(evidencia, DateTime.UtcNow);
            }
            await tce.SaveChangesAsync();
        }

        var corte = DateTime.UtcNow;
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var ambito = AmbitoTenantExplicito.Establecer(_tce.Id);
        var usuario = new CurrentUserServiceFalso();
        await using var db = Contexto(_tce.Id, _gestora, usuario);
        var informe = new InformeSombraInbound(db, new TenantActualAmbiental { TenantId = _tce.Id }, usuario,
            new TenantsSombraInbound(new HashSet<Guid> { _tce.Id }), TimeProvider.System);
        (await informe.MedirAsync(inicio, fin, corte, default)).Should().BeEmpty();
        var cotejo = (await informe.MedirAsync(inicio.AddHours(-1), fin, corte, default))
            .Single(r => r.Metodo.VersionReglas == "reglas-2" && r.OcultaAlGestorCae);
        cotejo.NoComparablesPorMotivo.GetValueOrDefault(MotivoExclusionSombra.ExposicionPrevia).Should().Be(antes ? 1 : 0);
        cotejo.NoComparables.Should().Be(antes ? 1 : 0);
        cotejo.AprobacionesConfirmadas.Should().Be(antes ? 0 : 1);
        (await informe.MedirCapturaAsync(inicio, fin, fin, default)).Should().BeEmpty();
        (await informe.MedirCapturaAsync(fin, corte, corte, default)).Should().BeEmpty();
        var fila = (await informe.MedirCapturaAsync(inicio, fin, corte, default)).Single();
        fila.Should().Be(new CoberturaCapturaSombraInbound(_tipo, ViaVeredictoInbound.Manual, 3, 0, 2, 1, 1)
        { ConPropuestaOcultaYExposicion = antes ? 1 : 0 });
        fila.ConPropuestaOcultaSinExposicion.Should().Be(antes ? 0 : 1);
        fila.CoberturaSinExposicion.Should().Be(antes ? 0m : 1m / 3);
        fila.SinObservacionPrevia.Should().Be(1);
        fila.SoloAbstenciones.Should().Be(1);
        fila.CoberturaPropuestasOcultas.Should().Be(1m / 3);
    }

    [Fact]
    public async Task Informe_sombra_separa_el_corte_del_periodo_y_solo_compara_decisiones_materializadas()
    {
        var aprobada = Objeto();
        var rechazada = Objeto();
        var pendiente = Objeto();
        var inicio = DateTime.UtcNow.AddMinutes(-1);
        await using (var propietario = Contexto(_tce.Id))
        {
            propietario.ObservacionesSombraInbound.AddRange(Observacion(aprobada), Observacion(rechazada), Observacion(pendiente));
            await propietario.SaveChangesAsync();
        }

        var fin = DateTime.UtcNow;
        var idAprobada = await RegistrarAsync(_gestora, aprobada.DocumentoOrigenId, validar: true);
        var idRechazada = await RegistrarAsync(_gestora, rechazada.DocumentoOrigenId);
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        var aceptada = await EvidenciaDelVeredictoAsync(aprobada.DocumentoOrigenId, _gestora);
        var denegada = await EvidenciaDelVeredictoAsync(rechazada.DocumentoOrigenId, _gestora, rechazo: "No se lee la fecha.");
        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            (await tce.VeredictosInbound.SingleAsync(v => v.Id == idAprobada)).Materializar(aceptada, DateTime.UtcNow);
            (await tce.VeredictosInbound.SingleAsync(v => v.Id == idRechazada)).Materializar(denegada, DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }

        var corte = DateTime.UtcNow;
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var ambito = AmbitoTenantExplicito.Establecer(_tce.Id);
        var usuario = new CurrentUserServiceFalso();
        await using var db = Contexto(_tce.Id, _gestora, usuario);
        var informe = new InformeSombraInbound(db, new TenantActualAmbiental { TenantId = _tce.Id }, usuario,
            new TenantsSombraInbound(new HashSet<Guid> { _tce.Id }), TimeProvider.System);

        var provisional = (await informe.MedirAsync(inicio, fin, fin, default)).Single();
        provisional.SinVeredictoDefinitivo.Should().Be(3);
        provisional.AprobacionesSinVeredictoDefinitivo.Should().Be(3);
        provisional.CoberturaRevisionAprobaciones.Should().Be(0m);
        provisional.PrecisionAprobaciones.Should().BeNull();
        provisional.ProporcionOriginalesSinDiscrepancias.Should().BeNull();
        var final = (await informe.MedirAsync(inicio, fin, corte, default)).Single();
        final.TipoDocumentoId.Should().Be(_tipo);
        final.Observaciones.Should().Be(3);
        final.SinVeredictoDefinitivo.Should().Be(1);
        final.AprobacionesConfirmadas.Should().Be(1);
        final.AprobacionesRechazadas.Should().Be(1);
        final.CausasDeAprobacionesNoConfirmadas.Should().ContainSingle()
            .Which.Should().Be(new KeyValuePair<CausaRechazoEvidenciaInbound, int>(CausaRechazoEvidenciaInbound.Ilegible, 1));
        final.PrecisionAprobaciones.Should().Be(0.5m);
        final.AprobacionesPropuestas.Should().Be(3);
        final.AprobacionesSinVeredictoDefinitivo.Should().Be(1);
        final.CoberturaRevisionAprobaciones.Should().Be(2m / 3);
        final.OriginalesDistintosConAprobacionEvaluada.Should().Be(1);
        final.OriginalesConDecisionesMixtas.Should().Be(1);
        final.ProporcionOriginalesSinDiscrepancias.Should().Be(0m);
        (await informe.MedirAsync(fin, corte, corte, default)).Should().BeEmpty();
        var comparacion = (await informe.CompararAsync(inicio, fin, corte, corte, default)).Single();
        comparacion.Anterior.Should().BeEquivalentTo(final);
        var conPlazo = (await informe.CompararConSeguimientoAsync(inicio, fin, corte, corte,
            TimeSpan.FromDays(1), default)).Single();
        conPlazo.Anterior!.SinSeguimientoCompleto.Should().Be(3);
        conPlazo.Anterior.Observaciones.Should().Be(0);
        conPlazo.Anterior.PrecisionAprobaciones.Should().BeNull();
        conPlazo.Anterior.CoberturaRevisionAprobaciones.Should().BeNull();
        comparacion.Actual.Should().BeNull();
        comparacion.VariacionPrecisionAprobaciones.Should().BeNull();
        (final.MedianaHastaVeredicto > TimeSpan.Zero).Should().BeTrue();
        (final.Percentil90HastaVeredicto >= final.MedianaHastaVeredicto).Should().BeTrue();
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task Informe_sombra_separa_abstenciones_sin_veredicto_por_motivo()
    {
        var fila = Observacion(Objeto(), abstenerse: true);
        await using (var propietario = Contexto(_tce.Id))
        {
            propietario.ObservacionesSombraInbound.Add(fila);
            await propietario.SaveChangesAsync();
        }

        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var ambito = AmbitoTenantExplicito.Establecer(_tce.Id);
        var usuario = new CurrentUserServiceFalso();
        await using var db = Contexto(_tce.Id, _gestora, usuario);
        var informe = new InformeSombraInbound(db, new TenantActualAmbiental { TenantId = _tce.Id }, usuario,
            new TenantsSombraInbound(new HashSet<Guid> { _tce.Id }), TimeProvider.System);
        var t = fila.PropuestaEnUtc;
        var corte = DateTime.UtcNow;
        var comparacion = (await informe.CompararAsync(t.AddSeconds(-1), t, corte, corte, default)).Single();
        comparacion.Anterior.Should().BeNull();
        var r = comparacion.Actual!;
        r.AbstencionesPorMotivo[MotivoCotejoSombra.SinLectura].Should().Be(1);
        r.AbstencionesAlCotejar.Should().Be(1);
        r.Abstenciones.Should().Be(0);
        r.PrecisionAprobaciones.Should().BeNull();
    }

    [Fact]
    public async Task Informe_sombra_no_pierde_una_propuesta_entre_periodos_contiguos_con_decimas_de_microsegundo()
    {
        var fila = Observacion(Objeto());
        await using (var propietario = Contexto(_tce.Id))
        {
            propietario.ObservacionesSombraInbound.Add(fila);
            await propietario.SaveChangesAsync();
        }

        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var ambito = AmbitoTenantExplicito.Establecer(_tce.Id);
        var usuario = new CurrentUserServiceFalso();
        await using var db = Contexto(_tce.Id, _gestora, usuario);
        var informe = new InformeSombraInbound(db, new TenantActualAmbiental { TenantId = _tce.Id }, usuario,
            new TenantsSombraInbound(new HashSet<Guid> { _tce.Id }), TimeProvider.System);
        var t = fila.PropuestaEnUtc;
        var frontera = t.AddTicks(1);
        var corte = DateTime.UtcNow;
        (await informe.MedirAsync(t.AddSeconds(-1), t, corte, default)).Should().BeEmpty();
        (await informe.MedirAsync(t, frontera, corte, default)).Should().ContainSingle().Which.Observaciones.Should().Be(1);
        (await informe.MedirAsync(frontera, corte, corte, default)).Should().BeEmpty();
        var comparacion = (await informe.CompararAsync(t, frontera, corte, corte, default)).Single();
        comparacion.Anterior!.Observaciones.Should().Be(1);
        comparacion.Actual.Should().BeNull();
    }

    [Fact]
    public async Task Informe_sombra_compara_solo_las_dos_liquidaciones_pedidas_con_la_misma_regla()
    {
        var inicio = DateTime.UtcNow.AddSeconds(-1);
        var huella = new string('A', 64);
        ObservacionSombraInbound Fila(string mes) => ObservacionSombraInbound.Crear(Objeto(),
            new MetodoValidacionInbound($"experimental-sello-2/Rnt/{mes}/{huella}"),
            PropuestaValidacionInbound.Abstenerse, MotivoCotejoSombra.SinLectura, true);
        await using var propietario = Contexto(_tce.Id);
        propietario.ObservacionesSombraInbound.Add(Fila("2026-10"));
        await propietario.SaveChangesAsync();
        var frontera = DateTime.UtcNow;
        propietario.ObservacionesSombraInbound.AddRange(Fila("2026-11"), Fila("2026-09"));
        await propietario.SaveChangesAsync();
        var corte = DateTime.UtcNow;
        var usuario = new CurrentUserServiceFalso();
        await using var db = Contexto(_tce.Id, _gestora, usuario);
        var informe = new InformeSombraInbound(db, new TenantActualAmbiental { TenantId = _tce.Id }, usuario,
            new TenantsSombraInbound(new HashSet<Guid> { _tce.Id }), TimeProvider.System);
        var leer = () => informe.CompararLiquidacionesAsync(inicio, frontera, corte, corte, new DateOnly(2026, 10, 1),
            TimeSpan.FromTicks(1), default);
        await leer.Should().ThrowAsync<InvalidOperationException>();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var ambito = AmbitoTenantExplicito.Establecer(_tce.Id);
        var par = (await leer()).Should().ContainSingle().Subject;
        par.Anterior!.AbstencionesAlCotejar.Should().Be(1);
        par.Actual!.AbstencionesAlCotejar.Should().Be(1);
        par.VariacionPrecisionAprobaciones.Should().BeNull();
    }

    [Fact]
    public async Task Informe_sombra_requiere_sistema_sin_sesion_y_un_solo_Tenant_explicito_habilitado()
    {
        var corte = DateTime.UtcNow;
        var usuario = new CurrentUserServiceFalso();
        await using var db = Contexto(_tce.Id, _gestora, usuario);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var lista = new TenantsSombraInbound(new HashSet<Guid> { _tce.Id });
        var informe = new InformeSombraInbound(db, tenant, usuario, lista, TimeProvider.System);
        var leer = () => informe.MedirAsync(corte.AddDays(-1), corte, corte, default);
        var captura = () => informe.MedirCapturaAsync(corte.AddDays(-1), corte, corte, default);
        await captura.Should().ThrowAsync<InvalidOperationException>();
        var comparar = () => informe.CompararAsync(corte.AddDays(-2), corte.AddDays(-1), corte, corte, default);
        await comparar.Should().ThrowAsync<InvalidOperationException>();
        await leer.Should().ThrowAsync<InvalidOperationException>();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        await leer.Should().ThrowAsync<InvalidOperationException>();
        using (AmbitoTenantExplicito.Establecer(_otro.Id))
            await leer.Should().ThrowAsync<InvalidOperationException>();
        using var ambito = AmbitoTenantExplicito.Establecer(_tce.Id);
        var conSesion = () => new InformeSombraInbound(db, tenant, Usuario(_tce.Id, _gestora), lista, TimeProvider.System)
            .MedirAsync(corte.AddDays(-1), corte, corte, default);
        await conSesion.Should().ThrowAsync<InvalidOperationException>();
        var deshabilitado = () => new InformeSombraInbound(db, tenant, usuario, new(new HashSet<Guid>()), TimeProvider.System)
            .MedirAsync(corte.AddDays(-1), corte, corte, default);
        await deshabilitado.Should().ThrowAsync<InvalidOperationException>();
        var futuro = () => informe.MedirAsync(corte.AddDays(-1), corte, corte.AddDays(1), default);
        await futuro.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await leer()).Should().BeEmpty();
        (await comparar()).Should().BeEmpty();
    }
}
