using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Una_retirada_vigente_no_recupera_una_correccion_anterior()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector,
            actorAuditoria: new ActorCorreccion(ActorAuditoria.Normal(_usuarioLector)));
        var repositorio = new CorreccionPerfilTrabajadorRepository(contexto);
        var inicial = CorreccionInicial();
        repositorio.Agregar(inicial);
        await contexto.SaveChangesAsync();
        var retirada = inicial.Retirar(_hoy);
        repositorio.Agregar(retirada);
        await contexto.SaveChangesAsync();
        (await repositorio.ObtenerVigenteAsync(_vigente.Id, _contratista.Id, _ana, _hoy, default))!.Id.Should().Be(inicial.Id);
        (await repositorio.ObtenerVigenteAsync(_vigente.Id, _contratista.Id, _ana, _hoy.AddDays(1), default)).Should().BeNull();
        (await repositorio.ObtenerUltimaAsync(_vigente.Id, _contratista.Id, _ana, default))!.Id.Should().Be(retirada.Id);
    }

    [Fact]
    public async Task Perfil_asignado_exige_contrato_legible_asignacion_y_consentimiento_en_cada_lectura()
    {
        var sinAsignar = await DeclararPerfilesAsync();
        var consultas = new List<string>();
        await using var contexto = Contexto(_lector.Id, _usuarioLector, consultas: consultas);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync())
            .Should().Be("cae_app_runtime");
        var lector = new LecturaPerfilAsignadoEnBase(contexto);
        var vigente = await lector.LeerAsync(_vigente.Id, _ana, default);
        consultas.Should().ContainSingle(sql => sql.Contains("app_inbound_perfil_asignado", StringComparison.Ordinal))
            .Which.Should().MatchRegex(@"public\.app_inbound_perfil_asignado\(@\w+,\s*@\w+\)");
        vigente!.Perfil.CodigoPuesto.Should().Be(Puesto);
        vigente.TenantOrigenId.Should().Be(_contratista.Id);
        vigente.TenantTceId.Should().Be(_lector.Id);
        var traza = (await TrazasDePerfilesAsync()).Should().ContainSingle().Which;
        traza.UsuarioId.Should().Be(_usuarioLector);
        traza.ConsentimientoId.Should().Be(_consentimiento);
        (await lector.LeerAsync(_vigente.Id, sinAsignar, default)).Should().BeNull();
        (await lector.LeerAsync(_vigente.Id, _eva, default)).Should().BeNull();
        await using var ajeno = Contexto(_otroLector.Id, _usuarioOtroLector);
        (await new LecturaPerfilAsignadoEnBase(ajeno).LeerAsync(_vigente.Id, _ana, default)).Should().BeNull();

        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }
        var anteriores = (await TrazasDePerfilesAsync()).Count;
        (await lector.LeerAsync(_vigente.Id, _ana, default)).Should().BeNull();
        (await TrazasDePerfilesAsync()).Should().HaveCount(anteriores);
    }

    [Fact]
    public async Task Una_correccion_solo_llega_al_sujeto_confirmado_en_ambos_sentidos_y_cesa_al_revocar()
    {
        var vecino = await DeclararPerfilesAsync();
        await PrepararCatalogoCorreccionAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector,
            actorAuditoria: new ActorCorreccion(ActorAuditoria.Normal(_usuarioLector)));
        var tipo = new TipoDocumento("Formación de montaje", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();
        var plantilla = PlantillaRequisitos.ParaPuesto(_puestoCorreccion);
        var nivel = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        contexto.PlantillasRequisitos.Add(plantilla);
        new CorreccionPerfilTrabajadorRepository(contexto).Agregar(CorreccionInicial());
        await contexto.SaveChangesAsync();

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var inversa = new LectorRequerimientosTecEnBase(tec);
        async Task Comprobar(bool esperado)
        {
            var calculo = await ValoradorRequisitoInbound.ExigidosAsync(contexto, contexto, contexto, _vigente.CentroId,
                [_vigente], _hoy, false, default, sujetos: [(_vigente.Id, _ana), (_vigente.Id, vecino)]);
            bool SePide(Guid sujeto) => calculo.Pedidos(_vigente.Id, null, EntidadRequisito.Trabajador, sujeto)
                .SelectMany(r => r.Niveles).Any(n => n.Requisito?.Id == nivel.Id);
            SePide(_ana).Should().Be(esperado);
            SePide(vecino).Should().BeFalse();
            var filas = await inversa.RequisitosAsync();
            filas.Any(r => r.ContratoAccesoId == _vigente.Id && r.RequisitoId == nivel.Id
                && r.AsignacionPerfilId.HasValue).Should().Be(esperado);
        }
        await Comprobar(true);
        var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
        consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        await Comprobar(false);
    }

    [Fact]
    public async Task Un_puesto_sin_catalogar_conserva_las_capas_declaradas_aunque_se_retire_el_codigo()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        const string puestoLibre = "puesto-sin-catalogar";
        tec.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(_ana, puestoLibre,
            [_actividadCorreccion.Codigo], [_riesgoCorreccion.Codigo], "12345678901234", await DiaDeLecturaAsync(tec)));
        await tec.SaveChangesAsync();

        await using var tce = Contexto(_lector.Id, _usuarioLector,
            actorAuditoria: new ActorCorreccion(ActorAuditoria.Normal(_usuarioLector)));
        (await tce.CatalogoPuestos.AnyAsync(p => p.Codigo == puestoLibre)).Should().BeFalse();
        var tipo = new TipoDocumento("Formación de montaje", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tce.TiposDocumento.Add(tipo);
        await tce.SaveChangesAsync();
        var plantilla = PlantillaRequisitos.ParaActividad(_actividadCorreccion);
        var nivel = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        tce.PlantillasRequisitos.Add(plantilla);
        await tce.SaveChangesAsync();

        async Task ComprobarAsync()
        {
            var perfiles = await ((ILotePerfilesAsignados)tce).LeerPerfilesAsync([(_vigente.Id, _ana)], default);
            var perfil = perfiles.Should().ContainSingle().Which;
            perfil.PuestoId.Should().BeEmpty();
            perfil.ActividadIds.Should().Equal(_actividadCorreccion.Id);
            perfil.RiesgoIds.Should().Equal(_riesgoCorreccion.Id);
            var calculo = await ValoradorRequisitoInbound.ExigidosAsync(tce, tce, tce, _vigente.CentroId,
                [_vigente], _hoy, false, default, sujetos: [(_vigente.Id, _ana)]);
            calculo.Pedidos(_vigente.Id, null, EntidadRequisito.Trabajador, _ana)
                .SelectMany(r => r.Niveles).Should().Contain(n => n.Requisito != null && n.Requisito.Id == nivel.Id);
            var filas = await new LectorRequerimientosTecEnBase(tec).RequisitosAsync();
            filas.Should().Contain(r => r.ContratoAccesoId == _vigente.Id && r.RequisitoId == nivel.Id
                && r.AsignacionPerfilId.HasValue);
        }

        await ComprobarAsync();
        await using var propietario = Contexto(_lector.Id);
        (await propietario.CatalogoActividades.SingleAsync(a => a.Id == _actividadCorreccion.Id)).Retirar();
        (await propietario.CatalogoRiesgos.SingleAsync(r => r.Id == _riesgoCorreccion.Id)).Retirar();
        await propietario.SaveChangesAsync();
        await ComprobarAsync();
    }

    [Fact]
    public async Task El_lote_de_perfiles_conserva_la_traza_al_revertir_el_calculo()
    {
        await DeclararPerfilesAsync();
        await PrepararCatalogoCorreccionAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector,
            actorAuditoria: new ActorCorreccion(ActorAuditoria.Normal(_usuarioLector)));
        new CorreccionPerfilTrabajadorRepository(contexto).Agregar(CorreccionInicial());
        await contexto.SaveChangesAsync();

        var lector = (ILotePerfilesAsignados)contexto;
        await using (var transaccion = await contexto.Database.BeginTransactionAsync())
        {
            var perfiles = await lector.LeerPerfilesAsync([(_vigente.Id, _ana)], default);
            perfiles.Should().ContainSingle().Which.PuestoId.Should().Be(_puestoCorreccion.Id);
            await transaccion.RollbackAsync();
        }

        (await TrazasDePerfilesAsync()).Should().ContainSingle().Which.UsuarioId.Should().Be(_usuarioLector);
    }

    [Fact]
    public async Task El_Actor_Sistema_con_la_identidad_de_quien_decidio_lee_el_perfil_y_deja_su_traza()
    {
        await DeclararPerfilesAsync();
        await PrepararCatalogoCorreccionAsync();
        using (AmbitoActorAuditoria.EstablecerSistema())
        using (AmbitoTenantExplicito.Establecer(_lector.Id))
        {
            await using var contexto = Contexto(_lector.Id, _usuarioLector);
            (await ((IPlantillasDeProceso)contexto).EsProcesoAsync()).Should().BeFalse();
            var perfiles = await ((ILotePerfilesAsignados)contexto).LeerPerfilesAsync([(_vigente.Id, _ana)], default);
            perfiles.Should().ContainSingle().Which.TrabajadorId.Should().Be(_ana);
        }
        (await TrazasDePerfilesAsync()).Should().ContainSingle().Which.UsuarioId.Should().Be(_usuarioLector);
    }

    [Fact]
    public async Task Las_capas_de_proceso_exigen_el_ambito_del_Actor_Sistema_y_no_leen_declaraciones_sin_evidencia()
    {
        var consultas = new List<string>();
        await using var contexto = Contexto(_lector.Id, usuarioActual: new CurrentUserServiceFalso(), consultas: consultas);
        var proceso = (IPlantillasDeProceso)contexto;
        var pares = new[] { (Contrato: _vigente.Id, Trabajador: Guid.NewGuid()) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => proceso.LeerPlantillasAsync(pares, default));
        using (AmbitoActorAuditoria.EstablecerSistema())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => proceso.LeerPlantillasAsync(pares, default));
            using var tenant = AmbitoTenantExplicito.Establecer(_lector.Id);
            (await proceso.EsProcesoAsync()).Should().BeTrue();
            (await proceso.LeerPlantillasAsync(pares, default)).Should().BeEmpty();
        }

        consultas.Should().ContainSingle(sql => sql.Contains("app_inbound_capas_de_proceso", StringComparison.Ordinal));
        (await TrazasDePerfilesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Perfil_asignado_no_entrega_datos_si_se_puede_revertir_la_traza()
    {
        await DeclararPerfilesAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LecturaPerfilAsignadoEnBase(contexto).LeerAsync(_vigente.Id, _ana, default));
    }
}
