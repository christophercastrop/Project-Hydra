using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Plataforma;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

/// <summary>
/// El certificado de aptitud desde dos altas reales, la del Cliente empresarial y la de la Empresa contratista. Ningún tipo se
/// crea ni se marca aquí: los dos catálogos son los del alta. Autorizar y leer corren como <c>cae_app_runtime</c> con las
/// cuentas que creó el alta; el contrato, lo que pide, la asignación y el archivo se siembran.
/// </summary>
public partial class CrearOperadorCaeExternoBajoRuntimeTests
{
    [Fact]
    public async Task Tras_dos_altas_reales_y_autorizar_en_el_primer_acceso_el_Cliente_empresarial_lee_el_certificado_original()
    {
        const string cifTec = "B12345674";
        var tce = (await CrearPropietarioAsync(AltaPropietario("ana@planta-norte.test") with
        {
            NombreOrganizacion = "Planta Norte",
            RazonSocial = "Planta Norte SL",
            Cif = "B10380186",
        })).Valor;
        var tec = (await CrearPropietarioAsync(AltaPropietario())).Valor;
        (await RegistrarAsync(tec.TenantId)).EsExitoso.Should().BeTrue();

        var contenido = "%PDF certificado de aptitud de Ana"u8.ToArray();
        var carpeta = Path.Combine(Path.GetTempPath(), $"caemanager-dos-altas-{Guid.NewGuid():N}");
        try
        {
            var proteccion = new EphemeralDataProtectionProvider();
            DiskFileStorageService Almacen(Guid tenant) => new(
                Options.Create(new DiskFileStorageServiceOptions { Ruta = carpeta }), null!, new TenantActualAmbiental { TenantId = tenant },
                proteccion, new AlertaOperativaInerte(), NullLogger<DiskFileStorageService>.Instance,
                new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));

            var contrato = await SembrarContratoAsync(tce.TenantId, tec.TenantId, cifTec);
            var referencia = await Almacen(tec.TenantId).GuardarAsync(new MemoryStream(contenido), "aptitud.pdf");
            var certificado = await SembrarCertificadoAsync(tec, tce.TenantId, contrato, referencia);

            await using (var db = ContextoDeSiembra(tce.TenantId))
            {
                (await db.PlantillasRequisitos.AnyAsync()).Should().BeFalse("el alta no pide ningún documento: lo configura el Cliente empresarial");
                (await db.TiposDocumento.SingleAsync(t => t.Nombre == TipoDocumento.NombreCertificadoAptitud))
                    .SoloConclusionAptitud.Should().BeTrue("se pide el tipo del alta, no uno creado aquí");
                await PedidosDelCentroDePrueba.PedirAsync(db, contrato.CentroId, PedidosDelCentroDePrueba.CertificadoAptitud);
            }

            (await LeerAsync(tce, contrato, certificado, Almacen(tce.TenantId)))
                .Should().BeNull("control: la Empresa contratista todavía no ha autorizado la lectura");

            var autorizado = await AutorizarEnElPrimerAccesoAsync(tec, cifTec);
            autorizado.EsExitoso.Should().BeTrue(autorizado.EsFallido ? autorizado.Error.Mensaje : null);

            var abierto = await LeerAsync(tce, contrato, certificado, Almacen(tce.TenantId));
            abierto.Should().NotBeNull("el tipo del alta nace marcado, el contrato lo pide y la autorización está dada");
            SHA256.HashData(abierto!.Contenido).Should().Equal(SHA256.HashData(contenido));

            await using (var db = ContextoDeSiembra(tce.TenantId))
                await PedidosDelCentroDePrueba.BorrarAsync(db, contrato.CentroId);
            (await LeerAsync(tce, contrato, certificado, Almacen(tce.TenantId)))
                .Should().BeNull("con la autorización dada, un contrato como lo deja el alta, que no lo pide, no lo entrega");
        }
        finally
        {
            if (Directory.Exists(carpeta)) Directory.Delete(carpeta, recursive: true);
        }
    }

    private async Task<ContratoAcceso> SembrarContratoAsync(Guid tce, Guid tec, string cifTec)
    {
        await using var db = ContextoDeSiembra(tce);
        var cliente = await db.Empresas.SingleAsync(e => e.EsPropia);
        var contratista = new Empresa("Frío Sur SL", cifTec);
        db.Empresas.Add(contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Planta Norte");
        db.Centros.Add(centro);
        await db.SaveChangesAsync();

        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contrato.VincularTenantContratista(tec);
        db.ContratosAcceso.Add(contrato);
        db.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_DosAltas",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        await db.SaveChangesAsync();
        return contrato;
    }

    private async Task<Guid> SembrarCertificadoAsync(
        TenantPropietarioCreado tec, Guid tce, ContratoAcceso contrato, string referencia)
    {
        var hoy = DiaDeNegocio.Hoy();
        Guid documento;
        await using (var db = ContextoDeSiembra(tec.TenantId))
        {
            var propia = await db.Empresas.SingleAsync(e => e.EsPropia);
            // El tipo, por su nombre y tal como lo dejó el alta.
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Nombre == TipoDocumento.NombreCertificadoAptitud);
            var ana = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            db.Trabajadores.Add(ana);
            var certificado = Documento.DeTrabajador(ana.Id, tipo.Id, hoy.AddMonths(-1), VigenciaDocumento.VenceEl(hoy.AddYears(1)), referencia);
            db.Documentos.Add(certificado);
            db.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(tce, tec.PrimerAdministradorUsuarioId, DateTime.UtcNow));
            db.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                tce, contrato.Id, contrato.CentroId, ana.Id, tec.PrimerAdministradorUsuarioId, DateTime.UtcNow));
            await db.SaveChangesAsync();
            documento = certificado.Id;
        }

        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_arnes.CadenaPropietario, tec.TenantId)).Should().Be(1);
        return documento;
    }

    private Task<Result> AutorizarEnElPrimerAccesoAsync(
        TenantPropietarioCreado tec, string cif) =>
        ComoAdministradorAsync(tec, async (servicios, db, usuario) => await new DarConsentimientoLecturaCommandHandler(
                new ConsentimientoLecturaRepository(db), usuario, TimeProvider.System, db, new AutorizacionInbound(usuario),
                new SesionPrivilegiadaActual(db, _seleccion, _sesion),
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(tec.PrimerAdministradorUsuarioId)), db,
                servicios.GetRequiredService<ITenantActual>(),
                new AdministradorDelTenantPropietarioEnBase(servicios.GetRequiredService<UserManager<ApplicationUser>>()), db,
                new TransaccionDeComando(db), db,
                // Como en staging: Production con la opción y el identificador de su Compose.
                new DisponibilidadAutorizacionUnica("Production", () => "true", () => DisponibilidadAutorizacionUnica.DespliegueStaging))
            .Handle(new(TextoAutorizacionUnica.Vigente.Version, new("Frío Sur SL", cif,
                await db.Empresas.Where(e => e.EsPropia).Select(e => e.Id).SingleAsync()), DesdePrimerAcceso: true), CancellationToken.None));

    private Task<ContenidoArchivoInboundDto?> LeerAsync(
        TenantPropietarioCreado tce, ContratoAcceso contrato, Guid documento,
        DiskFileStorageService almacen) =>
        ComoAdministradorAsync(tce, (_, db, usuario) => new ObtenerArchivoInboundQueryHandler(
                db, new AlcanceDatosServiceFalso(clienteIds: [contrato.ClienteEmpresarialId]), usuario, new LectorDocumentosInboundEnBase(db),
                new AdaptadorAlmacenOriginalesInbound(new LecturaDeDiscoDelTenantPropietario(almacen)), new AutorizacionInbound(usuario), db, db)
            .Handle(new(contrato.Id, documento), CancellationToken.None));

    private async Task<T> ComoAdministradorAsync<T>(
        TenantPropietarioCreado alta,
        Func<IServiceProvider, CaeManagerDbContext, CurrentUserServiceFalso, Task<T>> accion)
    {
        (_sesion.UsuarioId, _sesion.TenantOrigenId) = (alta.PrimerAdministradorUsuarioId, alta.TenantId);
        _actorAuditoria.Actual = alta.PrimerAdministradorUsuarioId;
        using var activo = AmbitoTenantExplicito.Establecer(alta.TenantId);
        using var ambito = _arnes.Servicios.CreateScope();
        return await accion(ambito.ServiceProvider, ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(),
            new CurrentUserServiceFalso(alta.PrimerAdministradorUsuarioId, Roles.Administrador, alta.TenantId,
                papel: PapelActivo.TenantDeOrigen));
    }

    /// <summary>Identidad propietaria con el sellado de Tenant: solo para sembrar.</summary>
    private CaeManagerDbContext ContextoDeSiembra(Guid tenant)
    {
        var actual = new TenantActualAmbiental { TenantId = tenant };
        return new(new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_arnes.CadenaPropietario)
            .AddInterceptors(new TenantSelladoInterceptor(actual)).Options, new EphemeralDataProtectionProvider(), actual);
    }
}
