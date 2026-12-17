using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

public class ToleranciaPorCentroBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    [Fact]
    public async Task La_previa_resuelve_por_requisito_Centro_y_Tenant_y_revisa_el_grupo_actual()
    {
        var norte = await datos.CrearCentroAsync(datos.X, "B10380186", "Norte");
        var sur = await datos.CrearCentroAsync(datos.X, "B10380210", "Sur");
        var otro = await datos.CrearCentroAsync(datos.Y, "B10380186", "Norte");

        async Task Configurar(Tenant tenant, params (Guid Centro, int Dias)[] centros)
        {
            await using var db = datos.Runtime(tenant);
            TipoDocumento Tipo(string nombre)
            {
                var tipo = new TipoDocumento(nombre, null, false, 0, AmbitoAplicacion.Trabajador,
                    sensibilidad: SensibilidadDocumental.DatosPersonales);
                tipo.EstablecerGrupo(GrupoTipoDocumento.RelacionLaboral);
                db.TiposDocumento.Add(tipo);
                return tipo;
            }

            var alta = Tipo("Alta laboral");
            var contrato = Tipo("Contrato laboral");
            await db.SaveChangesAsync();
            foreach (var (centro, dias) in centros)
            {
                var plantilla = PlantillaRequisitos.ParaCentro(centro);
                var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant,
                    ModoVigenciaRequisito.LaPoneElDocumento, null, dias, true, "Vigente", DestinatarioRequisito.Todos,
                    TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
                plantilla.AnadirRequisito(alta, null, atributos);
                plantilla.AnadirRequisito(contrato, null, atributos with { ToleranciaDias = null });
                db.PlantillasRequisitos.Add(plantilla);
            }
            await db.SaveChangesAsync();
        }

        async Task Comprobar(Tenant tenant, Guid centro, int? dias)
        {
            await using var db = datos.Runtime(tenant);
            var usuario = datos.Administrador(tenant);
            var consulta = new ObtenerQueSeLePediraInboundQueryHandler(db, db, db, db, db,
                new AlcanceDatosServiceFalso(), new AutorizacionInbound(usuario), new InvalidadorAlcanceInerte(),
                new TenantActualAmbiental { TenantId = tenant.Id }, usuario);
            var resultado = await consulta.Handle(ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(centro), default);
            if (dias is null)
            {
                resultado.Error.Codigo.Should().Be("QueSeLePedira.NoEncontrado");
                return;
            }
            var requisitos = resultado.Valor.Trabajadores;
            requisitos.Should().HaveCount(2);
            requisitos.Single(r => r.Nombre == "Alta laboral").Niveles.Single().ToleranciaDias.Should().Be(dias.Value);
            requisitos.Single(r => r.Nombre == "Contrato laboral").Niveles.Single().ToleranciaDias.Should().Be(0);
        }

        await Configurar(datos.X, (norte, 2), (sur, 5));
        await Configurar(datos.Y, (otro, 7));
        await Comprobar(datos.X, norte, 2);
        await Comprobar(datos.X, sur, 5);
        await Comprobar(datos.Y, otro, 7);
        await Comprobar(datos.X, otro, null);
        await Comprobar(datos.Y, norte, null);
        await using (var db = datos.Runtime(datos.X))
        {
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Nombre == "Alta laboral");
            tipo.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
            await db.SaveChangesAsync();
        }
        await Comprobar(datos.X, norte, 0);
        await Comprobar(datos.X, sur, 0);
        await Comprobar(datos.Y, otro, 7);
    }
}
