using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public partial class PublicacionFormularioCentroBajoRuntimeTests
{
    [Fact]
    public async Task La_regla_documental_del_permiso_se_recupera_sin_trabajo_y_recomprueba_cartera()
    {
        var centro = _requisitos.CentroId!.Value;
        var actividad = new ActividadCatalogo("montaje-prueba", "Montaje");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        var curso = plantilla.AnadirRequisito(_tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        await using (var semilla = Contexto(_tce.Id))
        {
            semilla.Add(actividad);
            await semilla.SaveChangesAsync();
            semilla.Add(plantilla);
            await semilla.SaveChangesAsync();
        }

        await using var db = Contexto(_tce.Id, _usuario);
        var matrices = new MatricesConcurrenciaCentro(db);
        var plan = new PlanificacionCentro(db);
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var visibles = new List<Guid> { centro };
        var cartera = new AlcanceDatosServiceFalso(centroIds: visibles);
        var puerta = new AutorizacionInboundQuePermite();
        var linea = new Linea(true);
        var consulta = new ObtenerReglaDocumentalPermisoQuery(centro, actividad.Id, TipoPermisoTrabajo.Electrico);
        var seleccion = new SimulacionDocumentalPermiso(actividad.Id, consulta.Tipo, [curso.Id], []);
        var alta = new PlanificarCentroCommand(centro, new ConfigurarDocumentosPermiso(null, seleccion));
        PlanificarCentroCommandHandler Editor(IInvalidadorAlcance invalidar) =>
            new(puerta, matrices, plan, cartera, invalidar, tenant, usuario, linea, new TransaccionDeComando(db), TimeProvider.System);
        ObtenerReglaDocumentalPermisoQueryHandler Lector(IInvalidadorAlcance invalidar) =>
            new(plan, matrices, cartera, puerta, linea, invalidar, tenant, usuario);
        var estable = new InvalidadorAlcanceInerte();
        (await Lector(estable).Handle(consulta, default))!.RevisionId.Should().BeNull();
        (await Editor(new RevocarAlReleer(visibles, 3)).Handle(alta, default)).EsExitoso.Should().BeFalse();
        (await db.Set<ReglaDocumentalPermisoCentro>().AnyAsync()).Should().BeFalse();
        visibles.Add(centro);
        var primera = (await Editor(estable).Handle(alta, default)).Valor;
        var recuperada = (await Lector(estable).Handle(consulta, default))!;
        recuperada.RevisionId.Should().Be(primera);
        recuperada.Seleccion.Formacion.Should().Equal(curso.Id);
        (await Lector(estable).Handle(consulta with { Tipo = TipoPermisoTrabajo.EnAltura }, default))!.RevisionId.Should().BeNull();
        (await Lector(new RevocarAlReleer(visibles, 2)).Handle(consulta, default)).Should().BeNull();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        var sql = new ReglasDocumentalesPermisoCentro().DownOperations.OfType<SqlOperation>().Single().Sql;
        await using var intento = new NpgsqlCommand(sql, conexion, transaccion);
        var fallo = await FluentActions.Awaiting(() => intento.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        fallo.Which.MessageText.Should().Be("No se puede descartar el historial documental de permisos.");
        await transaccion.RollbackAsync();
        (await plan.ReglasActualesAsync(centro, [actividad.Id], default)).Single().Id.Should().Be(primera);
        await using var comprobar = new NpgsqlCommand("""
            SELECT relforcerowsecurity FROM pg_class WHERE oid = 'public."ReglasDocumentalesPermisoCentro"'::regclass
            """, conexion);
        (await comprobar.ExecuteScalarAsync()).Should().Be(true);
    }
}
