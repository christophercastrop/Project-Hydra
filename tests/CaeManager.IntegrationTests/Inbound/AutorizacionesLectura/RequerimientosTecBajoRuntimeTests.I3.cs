using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Plantillas;
using CaeManager.IntegrationTests.DocumentosIa;
using CaeManager.Web.Reportes;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class RequerimientosTecBajoRuntimeTests
{
    public RequerimientosTecBajoRuntimeTests() { }

    private RequerimientosTecBajoRuntimeTests(Tenant propio, Tenant otro)
    {
        _tec = propio;
        _otroTec = otro;
    }

    internal static async Task<Type> ComprobarI3Async(Tenant propio, Tenant otro)
    {
        var escenario = new RequerimientosTecBajoRuntimeTests(propio, otro);
        try
        {
            await escenario.InitializeAsync();
            return await escenario.FormularioI3Async();
        }
        finally
        {
            await escenario.DisposeAsync();
        }
    }

    private async Task<Type> FormularioI3Async()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        using var documento = new PdfDocument();
        documento.AddPage();
        using var salida = new MemoryStream();
        documento.Save(salida);
        var pdf = salida.ToArray();
        var persona = await CrearTrabajadoraAsignadaAsync();
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id)).Should().Be(1);
        await using (var tec = Contexto(_tec.Id))
        {
            tec.ParametrosSistema.Add(new CaeManager.Domain.Configuracion.ParametroSistema(30, 7));
            await tec.SaveChangesAsync();
        }

        await using var origen = Contexto(_tce.Id);
        var tipo = new TipoDocumento("Formulario de acceso", null, false, 10, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        origen.Add(tipo);
        await origen.SaveChangesAsync();
        var requisitos = await origen.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.CentroId == _centro && p.Activa);
        var nivel = requisitos.AnadirRequisito(tipo, null,
            Basicos with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro });
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador,
            FormatoOrigenPlantilla.PdfVisual, tipo.Id, centroId: _centro, clienteId: _cliente);
        origen.Add(plantilla);
        await origen.SaveChangesAsync();
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, $"{_tce.Id:N}/ficha.pdf", Convert.ToHexString(SHA256.HashData(pdf)));
        var nombre = new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 15, 15, 200, 15, "Nombre",
            FuenteDatoPlantilla.TrabajadorNombreCompleto);
        version.EstablecerElementos([nombre]);
        var ahora = DateTime.UtcNow;
        version.Confirmar(_usuarioTce, ahora);
        origen.Add(version);
        await origen.SaveChangesAsync();
        plantilla.EstablecerVersionActual(version.Id);
        await origen.SaveChangesAsync();
        var publicacion = PublicacionFormularioCentro.Publicar(requisitos, nivel.Id, tipo, plantilla, version,
            "es", [], [nombre.Id], 10, 25, _usuarioTce, ahora);
        origen.Add(publicacion);
        await origen.SaveChangesAsync();

        var peticion = new DescargarFormularioCentroTecQuery(_activo, publicacion.Id, "es", [persona], []);
        var almacen = new AlmacenFormulario(pdf, _tce.Id);
        async Task<DescargaFormularioCentroTec?> DescargarAsync(Guid tenantId, Guid usuarioId)
        {
            var tenant = new TenantActualAmbiental { TenantId = tenantId };
            var usuario = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenantId, papel: PapelActivo.TenantDeOrigen);
            var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
                .AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuarioId))),
                    new TenantSelladoInterceptor(tenant),
                    new TenantRlsConnectionInterceptor(tenant, new SinSeleccion(), usuario,
                        BaseDatosPostgresDePruebas.FirmanteContextoRls)).Options;
            await using var db = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
            var puerta = new AutorizacionInbound(usuario);
            var consulta = new ObtenerRequerimientosTecQueryHandler(new LectorRequerimientosTecEnBase(db),
                db, db, db, db, db, db, usuario, puerta, new LectorVeredictosTecEnBase(db));
            var lector = new LectorArchivoFormularioCentroTecEnBase(db, new AdaptadorAlmacenOriginalesInbound(almacen));
            var memoria = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
            var handler = new DescargarFormularioCentroTecQueryHandler(puerta, tenant, usuario, new RequisitosDelPlan(consulta),
                lector, db, db, new CaeManager.Application.Contactos.NombresDeEmpresaPropia(db, db, tenant),
                memoria, new CompositorFormularioCentroEnProcesoAparte(LectorPdfDePruebas.Crear()));
            return await handler.Handle(peticion, default);
        }

        using var ajena = await DescargarAsync(_otroTec.Id, _usuarioOtroTec);
        ajena.Should().BeNull();
        almacen.Aperturas.Should().Be(0);
        using var propia = await DescargarAsync(_tec.Id, _usuarioTec);
        propia!.VersionId.Should().Be(version.Id);
        propia.Copias.Single().Trabajadores.Should().Equal(persona);
        almacen.Aperturas.Should().BePositive();
        return peticion.GetType();
    }
}
