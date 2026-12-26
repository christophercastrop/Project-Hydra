using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Trabajadores;

/// <summary>
/// Renovar un listado de personal con propuestas sin resolver, con <c>cae_app_runtime</c> y RLS: las propuestas del anterior
/// dejan de salir de la consulta en cuanto se guarda, así que solo la base real demuestra que se cuentan a tiempo.
/// </summary>
public class RenovarListadoDePersonalBajoRuntimeTests
{
    [Fact]
    public async Task Se_encola_el_analisis_del_nuevo_y_se_avisa_de_lo_que_quedaba_sin_resolver()
    {
        var tenant = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        var (gestor, quienRenueva) = (Guid.NewGuid(), Guid.NewGuid());
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, tenantActualPersonalizado: tenant);

        Guid anteriorId;
        await using (var scope = arnes.Servicios.CreateAsyncScope())
        {
            var siembra = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var empresa = new Empresa("Empresa Runtime S.L.", "B10380186");
            var cliente = Empresa.CrearComoCliente("Cliente Runtime S.A.", "A58818501", esCritico: false, notas: null, gestor);
            var tipo = new TipoDocumento("Listado de personal", 12, aplicaVencimientoAutomatico: true, orden: 1,
                AmbitoAplicacion.Empresa, requerido: RequisitoDocumental.Si);
            siembra.AddRange(empresa, cliente, tipo);
            await siembra.SaveChangesAsync();
            // Después de crearlo: al insertar un Tipo sin clasificar, la base apaga la lectura con IA.
            tipo.EstablecerLecturaIaActiva(true);
            tipo.EstablecerDeteccionTrabajadoresActiva(true);

            var anterior = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "original.pdf");
            siembra.AddRange(
                RelacionEmpresarial.Crear(empresa.Id, cliente.Id, DateTime.UtcNow), anterior,
                DeteccionTrabajador.Nuevo(anterior.Id, empresa.Id, "Persona", "Nueva", "99999999R"));
            await siembra.SaveChangesAsync();
            anteriorId = anterior.Id;
        }

        Guid nuevoId;
        await using (var scope = arnes.Servicios.CreateAsyncScope())
        {
            var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var usuario = new CurrentUserServiceFalso(quienRenueva);
            var cola = new TrabajoAnalisisDocumentoRepository(contexto);
            var resultado = await new RenovarDocumentoCommandHandler(
                    new DocumentoRepository(contexto), contexto, new AlcanceDatosServiceFalso(), contexto, cola, usuario,
                    new AcreditacionDocumentoPlataformaRepository(contexto), AltaAcreditacionesDePrueba.Con(contexto),
                    new SerializacionAltasAcreditacionEmpresa(contexto, new TransaccionDeComando(contexto), tenant), new PublisherFalso(),
                    contexto, new VerificadorArchivoAlmacenadoPermisivo(), AltaAcreditacionesDePrueba.GestionAutomatica(contexto, usuario),
                    new ActorAuditoriaFijoFalso(),
                    new RelevoDeteccionTrabajadoresService(contexto, contexto, cola, new NotificacionUsuarioRepository(contexto), usuario))
                .Handle(new RenovarDocumentoCommand(anteriorId, DiaDeNegocio.Hoy(), null, "renovado.pdf", null, NoCaduca: true), CancellationToken.None);
            resultado.EsExitoso.Should().BeTrue();
            nuevoId = resultado.Valor;
        }

        await using (var scope = arnes.Servicios.CreateAsyncScope())
        {
            var lectura = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await lectura.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            nuevoId.Should().NotBe(anteriorId);
            var trabajo = await lectura.TrabajosAnalisisDocumento.SingleAsync();
            trabajo.Tipo.Should().Be(TipoAnalisisDocumento.DeteccionTrabajadores);
            trabajo.DocumentoId.Should().Be(nuevoId);
            (await lectura.NotificacionesUsuario.Select(n => n.UsuarioDestinatarioId).ToListAsync())
                .Should().BeEquivalentTo([gestor, quienRenueva]);
        }
    }
}
