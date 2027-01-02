using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Riesgos;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    private (ObtenerRiesgosContratoQueryHandler Consulta, GestionarRiesgoContratoCommandHandler Cambios)
        OperacionesDeRiesgo(CaeManagerDbContext db, Guid? gestorCae = null)
    {
        var actor = gestorCae ?? _administrador;
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var usuario = new CurrentUserServiceFalso(
            actor, gestorCae is null ? Roles.Administrador : Roles.GestorCae, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var permiso = new AutorizacionInbound(usuario);
        var auditoria = new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(actor));
        var cartera = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
        var consulta = new ObtenerRiesgosContratoQueryHandler(db, db, tenant, usuario, auditoria, cartera, cartera, permiso, new LineaRiesgos());
        var reloj = new RelojDePrueba.RelojFijo(DateTimeOffset.UtcNow);
        var cambios = new GestionarRiesgoContratoCommandHandler(new ContratoAccesoRepository(db),
            new RiesgosContrato(db), db, db, tenant, usuario, auditoria, cartera, cartera, permiso,
            new TransaccionDeComando(db), db, new BandejaSalidaEventos(db, reloj), reloj);
        return (consulta, cambios);
    }

    [Fact]
    public async Task Riesgo_del_contrato_sigue_la_cartera_del_Gestor_CAE_en_las_tres_operaciones()
    {
        var catalogo = RiesgoCatalogo.Nuevo("rx8", "Riesgo de cartera");
        var otroCatalogo = RiesgoCatalogo.Nuevo("rx9", "Otro riesgo de cartera");
        var gestorConCartera = Guid.NewGuid();
        await using (var carga = Contexto(_propietario.Id))
        {
            carga.CatalogoRiesgos.AddRange(catalogo, otroCatalogo);
            var ahora = DateTime.UtcNow;
            var operacion = AsignacionOperacion.Interna(
                _propietario.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(_cliente), ahora.AddDays(-1), null, ahora);
            carga.AsignacionesOperacion.Add(operacion);
            carga.AsignacionesCartera.Add(
                AsignacionCartera.Interna(operacion, gestorConCartera, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
            await carga.SaveChangesAsync();
        }

        await using var db = Contexto(_propietario.Id, _administrador);
        var (consulta, cambios) = OperacionesDeRiesgo(db);
        var version = (await consulta.Handle(new(_contratoVigente), default))!.VersionContrato;
        GestionarRiesgoContratoCommand Pedir(CambioRiesgoContrato cambio) => new(_contratoVigente, version, cambio);
        (await cambios.Handle(Pedir(new CambioRiesgoContrato.Proponer(catalogo.Id)), default)).EsExitoso
            .Should().BeTrue("control: quien tiene el contrato a su alcance sí lo propone");
        var pendiente = (await consulta.Handle(new(_contratoVigente), default))!.Riesgos.Single();

        var gestor = Guid.NewGuid();
        await using (var deGestor = Contexto(_propietario.Id, gestor))
        {
            var (_, sinCartera) = OperacionesDeRiesgo(deGestor, gestor);
            CambioRiesgoContrato[] operaciones =
            [
                new CambioRiesgoContrato.Proponer(catalogo.Id, "Otro"),
                new CambioRiesgoContrato.Reutilizar(_contratoVigente, version, pendiente.Id, pendiente.Version),
                new CambioRiesgoContrato.Decidir(pendiente.Id, pendiente.Version, Validar: true),
                new CambioRiesgoContrato.Decidir(pendiente.Id, pendiente.Version, Validar: false),
            ];
            foreach (var operacion in operaciones)
                (await sinCartera.Handle(Pedir(operacion), default)).Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado", $"{operacion}");
        }

        var despues = (await consulta.Handle(new(_contratoVigente), default))!.Riesgos.Should().ContainSingle().Subject;
        (despues.Id, despues.Version, despues.Validado, despues.Descartado).Should().Be((pendiente.Id, pendiente.Version, false, false));
        (await db.EventosBandejaSalida.AnyAsync(e => e.AgregadoId == _contratoVigente && e.Tipo == RecalcularCumplimientoInbound.TipoEstable))
            .Should().BeFalse("sin decisión no se publica el recálculo");

        await using var conCartera = Contexto(_propietario.Id, gestorConCartera);
        (await OperacionesDeRiesgo(conCartera, gestorConCartera).Cambios.Handle(
                Pedir(new CambioRiesgoContrato.Proponer(otroCatalogo.Id)), default)).EsExitoso
            .Should().BeTrue("control: con ese Cliente empresarial en su cartera, el Gestor CAE sí lo propone");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Riesgo_del_contrato_exige_decision_humana_y_solo_validar_publica_recalculo(bool validar)
    {
        var riesgo = RiesgoCatalogo.Nuevo("rx1", "Riesgo sintético");
        await using (var carga = Contexto(_propietario.Id))
        {
            carga.CatalogoRiesgos.Add(riesgo);
            await carga.SaveChangesAsync();
        }

        await using var db = Contexto(_propietario.Id, _administrador);
        var (consulta, cambios) = OperacionesDeRiesgo(db);
        var ficha = (await consulta.Handle(new(_contratoVigente), default))!;
        ficha.Riesgos.Should().BeEmpty();
        var proponer = new GestionarRiesgoContratoCommand(_contratoVigente, ficha.VersionContrato, new CambioRiesgoContrato.Proponer(riesgo.Id));
        (await cambios.Handle(proponer, default)).EsExitoso.Should().BeTrue();
        (await cambios.Handle(proponer, default)).Error.Codigo.Should().Be("RiesgoContrato.Duplicado");
        var pendiente = (await consulta.Handle(new(_contratoVigente), default))!.Riesgos.Single();
        pendiente.Validado.Should().BeFalse();
        pendiente.Descartado.Should().BeFalse();
        var avisos = db.EventosBandejaSalida.Where(e => e.AgregadoId == _contratoVigente && e.Tipo == RecalcularCumplimientoInbound.TipoEstable);
        (await avisos.AnyAsync()).Should().BeFalse();
        var resolver = proponer with { Cambio = new CambioRiesgoContrato.Decidir(pendiente.Id, pendiente.Version, validar) };
        (await cambios.Handle(resolver, default)).EsExitoso.Should().BeTrue();
        (await cambios.Handle(resolver, default)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await avisos.CountAsync()).Should().Be(validar ? 1 : 0);
        var resuelto = (await consulta.Handle(new(_contratoVigente), default))!.Riesgos.Single();
        resuelto.Validado.Should().Be(validar);
        resuelto.Descartado.Should().Be(!validar);

        await using var otro = Contexto(_ajeno.Id, _administradorAjeno);
        (await otro.RiesgosContrato.AnyAsync(r => r.Id == pendiente.Id)).Should().BeFalse();
        (await consulta.Handle(new(_contratoAjeno), default)).Should().BeNull();

        var hoy = DiaDeNegocio.Hoy();
        var origen = await db.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        origen.Finalizar(hoy, hoy);
        var destino = ContratoAcceso.Crear(_cliente, _centro, _segundaContratista, hoy.AddDays(1), hoy.AddDays(30), null);
        db.ContratosAcceso.Add(destino);
        await db.SaveChangesAsync();
        var cerrada = (await consulta.Handle(new(origen.Id), default))!;
        cerrada.Riesgos.Single().ReutilizableComoPropuesta.Should().Be(validar);
        var copiar = new GestionarRiesgoContratoCommand(destino.Id, destino.Version,
            new CambioRiesgoContrato.Reutilizar(origen.Id, cerrada.VersionContrato, pendiente.Id, resuelto.Version));
        (await cambios.Handle(copiar, default)).EsExitoso.Should().Be(validar);
        var copiados = (await consulta.Handle(new(destino.Id), default))!.Riesgos;
        if (validar)
        {
            var nuevo = copiados.Single();
            nuevo.Id.Should().NotBe(pendiente.Id);
            nuevo.Validado.Should().BeFalse();
            nuevo.Descartado.Should().BeFalse();
            nuevo.RiesgoCatalogoId.Should().Be(riesgo.Id);
        }
        else
            copiados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Riesgo_del_contrato_relee_el_catalogo_tras_una_retirada_concurrente(bool validar)
    {
        await using var carga = Contexto(_propietario.Id);
        var riesgo = RiesgoCatalogo.Nuevo("rx2", "Riesgo de prueba");
        carga.Add(riesgo);
        await carga.SaveChangesAsync();
        await using var db = Contexto(_propietario.Id, _administrador);
        var propuesta = RiesgoContrato.Proponer(_contratoVigente, riesgo, _administrador);
        db.RiesgosContrato.Add(propuesta);
        if (validar)
        {
            await db.SaveChangesAsync();
            propuesta.Validar(_administrador, DateTime.UtcNow);
        }

        await using var tx = await carga.Database.BeginTransactionAsync();
        riesgo.Retirar();
        await carga.SaveChangesAsync();
        var pid = ((NpgsqlConnection)carga.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var guardar = db.SaveChangesAsync(plazo.Token);
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, guardar, "la propuesta y la validación esperan al catálogo");
        }
        finally
        {
            await tx.CommitAsync();
        }
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => guardar);
        error.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("CK_RiesgosContrato_CatalogoVigente");
        db.ChangeTracker.Clear();
        (await db.RiesgosContrato.AnyAsync(r => r.Validado)).Should().BeFalse();
        if (validar)
        {
            var pendiente = await db.RiesgosContrato.SingleAsync();
            pendiente.Descartar(_administrador, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
        else
            (await db.RiesgosContrato.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Riesgo_del_contrato_retirado_mientras_se_valida_revierte_la_decision_y_el_recalculo()
    {
        await using var carga = Contexto(_propietario.Id);
        var tipo = RiesgoCatalogo.Nuevo("rx3", "Riesgo de prueba");
        carga.Add(tipo);
        await carga.SaveChangesAsync();
        await using var db = Contexto(_propietario.Id, _administrador);
        var (consulta, cambios) = OperacionesDeRiesgo(db);
        var contrato = (await consulta.Handle(new(_contratoVigente), default))!;
        var solicitud = new GestionarRiesgoContratoCommand(_contratoVigente, contrato.VersionContrato,
            new CambioRiesgoContrato.Proponer(tipo.Id));
        (await cambios.Handle(solicitud, default)).EsExitoso.Should().BeTrue();
        var riesgo = (await consulta.Handle(new(_contratoVigente), default))!.Riesgos.Single();

        await using var tx = await carga.Database.BeginTransactionAsync();
        tipo.Retirar();
        await carga.SaveChangesAsync();
        var pid = ((NpgsqlConnection)carga.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var cambio = solicitud with { Cambio = new CambioRiesgoContrato.Decidir(riesgo.Id, riesgo.Version, true) };
        var decidir = cambios.Handle(cambio, plazo.Token);
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, decidir, "el catálogo todavía no ha confirmado la retirada");
        }
        finally
        {
            await tx.CommitAsync();
        }

        (await decidir).Error.Codigo.Should().Be("RiesgoContrato.Invalido");
        db.ChangeTracker.HasChanges().Should().BeFalse();
        (await db.EventosBandejaSalida.AnyAsync(e => e.AgregadoId == _contratoVigente &&
            e.Tipo == RecalcularCumplimientoInbound.TipoEstable)).Should().BeFalse();
        var actual = (await consulta.Handle(new(_contratoVigente), default))!.Riesgos.Single();
        actual.Validado.Should().BeFalse();
        actual.ActivoEnCatalogo.Should().BeFalse();
        (await cambios.Handle(solicitud with
        {
            Cambio = new CambioRiesgoContrato.Decidir(actual.Id, actual.Version, false)
        }, default)).EsExitoso.Should().BeTrue();
    }

    private sealed class LineaRiesgos : ISender
    {
        public Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default) =>
            request is LineaInboundVigenteQuery ? Task.FromResult((T)(object)true) : throw new NotSupportedException();

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
