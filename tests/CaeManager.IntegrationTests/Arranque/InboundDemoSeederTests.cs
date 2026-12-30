using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

/// <summary>
/// El almacén de la siembra Inbound en memoria. Exige un Tenant resuelto para guardar y cuelga cada clave de su carpeta, como
/// <c>DiskFileStorageService</c> (que aquí no se monta): la siembra guarda dentro del ámbito del Tenant TEC, no fuera. Cuenta
/// las llamadas para probar que una siembra inerte o rechazada no toca el almacén.
/// </summary>
internal sealed class AlmacenDeSiembraInboundEnMemoria : IFileStorageService
{
    private readonly Dictionary<string, byte[]> _archivos = [];

    public int Llamadas { get; private set; }

    public IReadOnlyDictionary<string, byte[]> Archivos => _archivos;

    /// <summary>Corre justo después de escribir un fichero: un test lo usa para hacer fallar el guardado de la fila que sigue.</summary>
    public Action? AlGuardar { get; set; }

    public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
    {
        Llamadas++;
        var tenantId = AmbitoTenantExplicito.TenantIdActual
            ?? throw new InvalidOperationException("No se puede guardar un archivo sin un tenant resuelto.");
        using var memoria = new MemoryStream();
        await contenido.CopyToAsync(memoria, cancellationToken);
        var clave = $"{tenantId:N}/{Guid.NewGuid():N}{Path.GetExtension(nombreArchivoOriginal)}";
        _archivos[clave] = memoria.ToArray();
        AlGuardar?.Invoke();
        return clave;
    }

    /// <summary>
    /// Corre al empezar a abrir un fichero: un test la usa para detener una subida después de comprobar la asignación y antes
    /// de guardar (la firma del archivo se verifica dentro del alta).
    /// </summary>
    public Func<Task>? AlAbrir { get; set; }

    public async Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
    {
        Llamadas++;
        if (AlAbrir is { } alAbrir)
            await alAbrir();
        return new MemoryStream(_archivos[identificador]);
    }

    public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
    {
        Llamadas++;
        _archivos.Remove(identificador);
        return Task.CompletedTask;
    }
}

/// <summary>
/// <b>La siembra Inbound de Development deja lo que declara, en el Tenant que lo posee, y una segunda pasada no escribe
/// nada.</b> Corre sobre PostgreSQL real con el <see cref="CaeManagerDbContext"/> como cae_app_runtime (RLS efectiva), igual
/// que el arranque fuera de la base local; cada recuento se lee dentro del ámbito del Tenant propietario de la fila, así que
/// una fila sembrada en el Tenant equivocado no se contaría.
/// </summary>
public sealed class InboundDemoSeederFixture : IAsyncLifetime
{
    internal ArnesDeArranqueRuntime Arnes { get; private set; } = null!;
    internal IConfiguration Configuracion { get; private set; } = null!;
    internal AlmacenDeSiembraInboundEnMemoria Almacen { get; } = new();

    public async Task InitializeAsync()
    {
        Arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true);
        Configuracion = new ConfigurationBuilder()
            .AddConfiguration(Arnes.Servicios.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { [InboundDemoSeeder.ClaveConfiguracion] = "true" })
            .Build();

        await SembrarAsync();
    }

    internal async Task SembrarAsync()
    {
        using var ambito = Arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        await InboundDemoSeeder.SeedAsync(
            sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<IUserStore<ApplicationUser>>(), Almacen, Configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);

        // Como en Program.cs: la línea Inbound, con el contexto de bootstrap y después de la siembra que crea su Tenant.
        await using var bootstrap = sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        await LineaInboundDemoSeeder.SeedAsync(bootstrap, Configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        // Y, como en Program.cs, el marcador de Tenant TEC participante de sus tres Tenants TEC, con el mismo contexto.
        await ParticipanteTecDemoSeeder.SeedAsync(bootstrap, Configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        // Y la confirmación, en nombre del Tenant TCE, de las asignaciones sembradas, que nacen pendientes.
        await ConfirmacionAsignacionesDemoSeeder.SeedAsync(bootstrap, Configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
    }

    public Task DisposeAsync() => Arnes.DisposeAsync().AsTask();
}

// Base propia: la renovación y el veredicto no deben alterar el lote que miden las pruebas de idempotencia.
public class InboundDemoSeguroTests(InboundDemoSeederFixture fixture) : IClassFixture<InboundDemoSeederFixture>
{
    private sealed class Originales(AlmacenDeSiembraInboundEnMemoria almacen) : IAlmacenOriginalesInbound
    {
        public Task<Stream> AbrirOriginalAsync(ArchivoInboundDto archivo, CancellationToken cancellationToken = default) =>
            almacen.AbrirAsync(archivo.ArchivoUrl!, cancellationToken);
    }

    [Fact]
    public async Task El_Tenant_TEC_renueva_el_seguro_desde_Requerimientos_y_ve_el_mismo_vencimiento_que_la_aptitud_del_Tenant_TCE()
    {
        const string nombre = "Seguro de Responsabilidad Civil";
        var hoy = DiaDeNegocio.Hoy();
        var vence = hoy.AddYears(1);
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var cuentas = await bootstrap.Users.IgnoreQueryFilters()
            .Where(u => u.Email == InboundDemoSeeder.EmailUsuarioMoncayo || u.Email == InboundDemoSeeder.EmailGestoraTce)
            .Select(u => new { u.Email, u.Id, u.TenantId }).ToDictionaryAsync(u => u.Email!);
        var moncayo = cuentas[InboundDemoSeeder.EmailUsuarioMoncayo];
        var gestora = cuentas[InboundDemoSeeder.EmailGestoraTce];

        ServiceProvider Aplicacion(Guid tenant, Guid usuario, string rol) =>
            AplicacionLecturasInbound.Crear(fixture.Arnes.CadenaPropietario, tenant, usuario,
                new CurrentUserServiceFalso(usuario, rol, tenant, papel: PapelActivo.TenantDeOrigen),
                new AlcanceDatosServiceFalso(), servicios =>
                {
                    servicios.AddLocalization();
                    servicios.AddSingleton(new OpcionesProcesoHerramientasPdf
                    {
                        RutaEnsamblado = typeof(SubidaDocumentoTenantTecConBackend).Assembly.Location,
                    });
                    servicios.AddSingleton<IFileStorageService>(fixture.Almacen);
                    servicios.AddSingleton<IAlmacenOriginalesInbound>(new Originales(fixture.Almacen));
                });

        // La del archivo que se entregaría a quien decide.
        async Task<string> HuellaAsync(CaeManagerDbContext db, Guid contrato, Guid documento)
        {
            var archivo = await new LectorDocumentosInboundEnBase(db).ArchivoAutorizadoAsync(contrato, documento);
            await using var original = await fixture.Almacen.AbrirAsync(archivo!.ArchivoUrl!);
            return Convert.ToHexString(await SHA256.HashDataAsync(original)).ToLowerInvariant();
        }

        await using var tec = Aplicacion(moncayo.TenantId, moncayo.Id, Roles.Administrador);
        await using var tce = Aplicacion(gestora.TenantId, gestora.Id, Roles.GestorCae);
        // El PDF genérico de la siembra está vigente. Hasta que se rechaza, la pantalla no ofrece «Subir».
        Guid contratoId, tipoId, anterior;
        using (AmbitoTenantExplicito.Establecer(gestora.TenantId))
        using (var ambito = tce.CreateScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            contratoId = await db.ContratosAcceso.Where(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo)
                .Select(c => c.Id).SingleAsync();
            tipoId = await db.TiposDocumento.Where(t => t.Nombre == nombre).Select(t => t.Id).SingleAsync();
            var originales = await new LectorDocumentosInboundEnBase(db).DocumentosAutorizadosAsync(contratoId);
            var generico = originales.Single(d => d.TipoDocumentoNombre == nombre);
            anterior = generico.DocumentoId;
            var rechazo = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(new RegistrarEvidenciaInboundCommand(
                contratoId, anterior, tipoId, null, new FechasDocumentoVistas(generico.FechaEmision, generico.FechaVencimiento),
                new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.DocumentoEquivocado, "Falta la póliza con la cobertura."),
                HuellaVista: await HuellaAsync(db, contratoId, anterior)));
            rechazo.EsExitoso.Should().BeTrue(rechazo.Error.Mensaje);
        }

        Guid requerimientoId;
        using (AmbitoTenantExplicito.Establecer(moncayo.TenantId))
        using (var ambito = tec.CreateScope())
        {
            var lista = ActivatorUtilities.CreateInstance<RequerimientosTenantTecConBackend>(ambito.ServiceProvider);
            var seguro = (await lista.ListarAsync()).Single(r => r.Nombre == nombre);
            requerimientoId = seguro.Id;
            seguro.Estado.Should().Be(EstadoRequerimientoTec.Rechazado);
            seguro.Accion.Should().Be(AccionRequerimientoTec.Subir);
            seguro.Criterio.Should().Be("Cobertura mínima de 600.000 € por siniestro.");
            var subida = ActivatorUtilities.CreateInstance<SubidaDocumentoTenantTecConBackend>(ambito.ServiceProvider);
            var pdf = InboundDemoPdf.Generar("Seguro RC de prueba: 600.000 EUR por siniestro");
            var respuesta = await subida.SubirAsync(new(seguro.Id,
                [new ArchivoSubidaTec("seguro-rc.pdf", pdf.Length, _ => new MemoryStream(pdf))], hoy, vence, null));
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido, respuesta.Mensaje);
        }

        ResultadoRequisito aptitud;
        Guid documentoId;
        using (AmbitoTenantExplicito.Establecer(gestora.TenantId))
        using (var ambito = tce.CreateScope())
        {
            var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var originales = await new LectorDocumentosInboundEnBase(db).DocumentosAutorizadosAsync(contratoId);
            documentoId = originales.Single(d => d.TipoDocumentoNombre == nombre && d.DocumentoId != anterior).DocumentoId;
            var vista = await HuellaAsync(db, contratoId, documentoId);
            var validacion = await emisor.Send(new RegistrarEvidenciaInboundCommand(
                contratoId, documentoId, tipoId, null, new FechasDocumentoVistas(hoy, vence),
                HuellaVista: vista)
            { Visualizacion = new(gestora.Id, documentoId, vista) });
            validacion.EsExitoso.Should().BeTrue(validacion.Error.Mensaje);
            var contrato = await db.ContratosAcceso.SingleAsync(c => c.Id == contratoId);
            var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
                db, db, db, contrato.CentroId, [contrato], hoy, false, CancellationToken.None);
            var evidencias = await db.EvidenciasInbound.Where(e => e.ContratoAccesoId == contrato.Id
                && e.TenantOrigenId == moncayo.TenantId && e.TrabajadorOrigenId == null).ToListAsync();
            aptitud = ValoradorRequisitoInbound.Evaluar(exigencias.De(contrato, EntidadRequisito.Empresa, null),
                evidencias, hoy, SujetoDelRequisitoInbound.EmpresaContratista).Single(r => r.Nombre == nombre).Resultado;
            aptitud.Estado.Should().Be(EstadoAptitudInbound.Apto);
            aptitud.Vencimiento.Should().Be(vence);
        }

        using (AmbitoTenantExplicito.Establecer(moncayo.TenantId))
        using (var ambito = tec.CreateScope())
        {
            var filas = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery());
            var renovado = filas.Single(r => r.Id == requerimientoId);
            renovado.Sujeto.Should().Be(SujetoRequerimientoTec.Empresa);
            renovado.BloqueaAcceso.Should().BeTrue();
            renovado.Veredicto!.DocumentoOrigenId.Should().Be(documentoId);
            renovado.Veredicto.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
            renovado.EstadoDocumento.Should().Be(EstadoDocumento.Vigente);
            renovado.DocumentoVencimiento.Should().Be(aptitud.Vencimiento);
            var lista = ActivatorUtilities.CreateInstance<RequerimientosTenantTecConBackend>(ambito.ServiceProvider);
            var visible = (await lista.ListarAsync()).Single(r => r.Id == requerimientoId);
            visible.Estado.Should().Be(EstadoRequerimientoTec.Validado);
            visible.Hasta.Should().Be(aptitud.Vencimiento);
        }
    }
}

public class InboundDemoSeederTests(InboundDemoSeederFixture fixture) : IClassFixture<InboundDemoSeederFixture>
{
    [Fact]
    public async Task El_Tenant_TEC_recibe_la_razon_social_de_la_Empresa_propia_del_Tenant_TCE()
    {
        var tceId = (await IdsAsync(InboundDemoSeeder.NombreTenantTce)).Single();
        await ComprobarNombreTceDesdeMoncayoAsync(fixture.Arnes, tceId, "Logística Delta Sur S.A.");
    }

    internal static async Task ComprobarNombreTceDesdeMoncayoAsync(ArnesDeArranqueRuntime arnes, Guid tceId, string esperado)
    {
        await using var db = arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var tecId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
        var usuarioId = await db.Users.IgnoreQueryFilters()
            .Where(u => u.TenantId == tecId && u.Email == InboundDemoSeeder.EmailUsuarioMoncayo).Select(u => u.Id).SingleAsync();
        var usuario = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tecId, papel: PapelActivo.TenantDeOrigen);
        await using var tec = ContextoConUsuario(arnes, tecId, usuario);

        var contratos = await new LectorContratosVinculadosTecEnBase(tec).ContratosVinculadosAsync();

        contratos.Should().NotBeEmpty().And.OnlyContain(c => c.TenantTceId == tceId && c.NombreTce == esperado);
    }

    [Fact]
    public async Task Los_centros_del_Cliente_empresarial_de_la_demo_conservan_la_via_Outbound()
    {
        var vias = await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, async db =>
        {
            var titular = await db.Empresas.SingleAsync(e => !e.EsPropia && e.RazonSocial == InboundDemoSeeder.ClienteEmpresarial);
            return await db.Centros.Where(c => c.ClienteId == titular.Id).Select(c => c.ViaAlta).ToListAsync();
        });
        vias.Should().HaveCount(3).And.OnlyContain(via => via == ViaAltaCentro.Outbound);
    }

    [Fact]
    public async Task El_Tenant_TCE_tiene_un_contrato_de_acceso_en_cada_estado()
    {
        var porEstado = await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, async db =>
            (await db.ContratosAcceso.ToListAsync()).GroupBy(c => c.EstadoEfectivo).ToDictionary(g => g.Key, g => g.Count()));

        porEstado.Should().BeEquivalentTo(new Dictionary<EstadoContratoAcceso, int>
        {
            [EstadoContratoAcceso.Activo] = 2,
            [EstadoContratoAcceso.PendienteDeConfirmar] = 1,
            [EstadoContratoAcceso.Suspendido] = 1,
            [EstadoContratoAcceso.Finalizado] = 1,
            [EstadoContratoAcceso.Cancelado] = 1,
            [EstadoContratoAcceso.Rechazado] = 1,
        });
    }

    [Fact]
    public async Task Los_contratos_llevan_condiciones_historial_y_su_Tenant_TEC()
    {
        var tecs = await IdsAsync(InboundDemoSeeder.NombreTenantMoncayo, InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.NombreTenantSomontano);

        await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, async db =>
        {
            var contratos = await db.ContratosAcceso.Include(c => c.HistorialVigencia).ToListAsync();
            var activo = contratos.Single(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo);
            activo.Condiciones.Should().NotBe(CondicionesContratoAcceso.SinFijar);
            activo.CupoTrabajadores.Should().Be(8);
            activo.HistorialVigencia.Select(h => h.Origen).Should().BeEquivalentTo([OrigenCambioVigencia.Edicion, OrigenCambioVigencia.Renovacion]);

            contratos.Single(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoSinVincular).TenantContratistaId.Should().BeNull();
            contratos.Where(c => c.Notas != InboundDemoSeeder.Contratos.MoncayoSinVincular)
                .Should().OnlyContain(c => c.TenantContratistaId != null && tecs.Contains(c.TenantContratistaId.Value));
            return 0;
        });
    }

    /// <summary>
    /// Cada contrato apunta al Tenant TEC de su Empresa contratista, y la Empresa contraparte local que nombra el contrato
    /// tiene el mismo CIF que la Empresa propia de ese Tenant TEC.
    /// </summary>
    [Theory]
    [InlineData(InboundDemoSeeder.Contratos.MoncayoActivo, InboundDemoSeeder.NombreTenantMoncayo)]
    [InlineData(InboundDemoSeeder.Contratos.MoncayoFinalizado, InboundDemoSeeder.NombreTenantMoncayo)]
    [InlineData(InboundDemoSeeder.Contratos.RiberaPendiente, InboundDemoSeeder.NombreTenantRibera)]
    [InlineData(InboundDemoSeeder.Contratos.RiberaSuspendido, InboundDemoSeeder.NombreTenantRibera)]
    [InlineData(InboundDemoSeeder.Contratos.SomontanoRechazado, InboundDemoSeeder.NombreTenantSomontano)]
    [InlineData(InboundDemoSeeder.Contratos.SomontanoCancelado, InboundDemoSeeder.NombreTenantSomontano)]
    public async Task Cada_contrato_va_al_Tenant_TEC_de_su_Empresa_contratista(string notas, string nombreTenantTec)
    {
        var tecId = (await IdsAsync(nombreTenantTec)).Single();
        var (vinculo, cifContraparte) = await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, async db =>
        {
            var contrato = await db.ContratosAcceso.SingleAsync(c => c.Notas == notas);
            var cif = await db.Empresas.Where(e => e.Id == contrato.EmpresaContratistaId).Select(e => e.Cif).SingleAsync();
            return (contrato.TenantContratistaId, cif);
        });
        var cifPropia = await EnTenantAsync(nombreTenantTec, db => db.Empresas.Where(e => e.EsPropia).Select(e => e.Cif).SingleAsync());

        vinculo.Should().Be(tecId);
        cifContraparte.Should().NotBeNullOrEmpty().And.Be(cifPropia);
    }

    [Fact]
    public async Task El_Tenant_TCE_tiene_sus_plantillas_de_requisitos_sin_requisito_base()
    {
        var (plantillas, requisitos, conBase) = await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, async db =>
        {
            var todas = await db.PlantillasRequisitos.Include(p => p.Requisitos).ToListAsync();
            return (todas.Count, todas.Sum(p => p.Requisitos.Count), todas.SelectMany(p => p.Requisitos).Count(r => r.RequisitoBaseId != null));
        });

        plantillas.Should().Be(2);
        requisitos.Should().Be(7);
        conBase.Should().Be(0, "el catálogo base de B-13 no tiene hoy requisitos activos que adoptar");
    }

    /// <summary>
    /// Solo el Tenant TCE tiene la línea Inbound, y la ve como cae_app_runtime dentro de su ámbito: el contexto de bootstrap
    /// escribió una única fila y en el Tenant correcto.
    /// </summary>
    [Fact]
    public async Task Solo_el_Tenant_TCE_tiene_la_linea_Inbound_vigente()
    {
        var lineas = await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, db => db.ProductosContratados.ToListAsync());
        lineas.Should().ContainSingle().Which.Should().Match<ProductoContratado>(p =>
            p.Linea == LineaProductoContratado.Inbound && p.Estado == EstadoProductoContratado.Vigente
            && p.PagadorStripeCustomerId == LineaInboundDemoSeeder.PagadorDemo);

        foreach (var tec in new[] { InboundDemoSeeder.NombreTenantMoncayo, InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.NombreTenantSomontano })
            (await EnTenantAsync(tec, db => db.ProductosContratados.CountAsync())).Should().Be(0, $"{tec} no contrata la línea Inbound");
    }

    /// <summary>
    /// D3 en la demo: los tres Tenants TEC llevan el marcador de Tenant TEC participante, puesto con el contexto de bootstrap
    /// (el trigger proteger_es_participante_tec rechaza al runtime), y ningún otro Tenant de la base lo lleva, tampoco el
    /// Tenant TCE. Se lee con el contexto de bootstrap, que ve todos los Tenants de la base.
    /// </summary>
    [Fact]
    public async Task Solo_los_tres_Tenants_TEC_llevan_el_marcador_de_participante_TEC()
    {
        var marcados = await MarcadosAsync();

        marcados.Should().BeEquivalentTo(ParticipanteTecDemoSeeder.NombresTenantsTec,
            "los Tenants TEC de la siembra, y ninguno más: ni el Tenant TCE ni el de plataforma ni los de otras siembras");
        marcados.Should().NotContain(InboundDemoSeeder.NombreTenantTce);
    }

    /// <summary>
    /// Idempotencia del marcador: otra pasada no lo quita ni lo pone en otro Tenant. Que tampoco escribe nada (ni la columna ni
    /// su registro de auditoría) lo mide <see cref="Una_segunda_siembra_no_escribe_nada"/>, que cuenta la auditoría de los
    /// cuatro Tenants.
    /// </summary>
    [Fact]
    public async Task Una_segunda_siembra_no_desmarca_ni_marca_otro_Tenant()
    {
        await fixture.SembrarAsync();

        (await MarcadosAsync()).Should().BeEquivalentTo(ParticipanteTecDemoSeeder.NombresTenantsTec);
    }

    /// <summary>
    /// DN-1 en la demo (2026-12-05, opción 1, punto 2): los tres Tenants TEC tienen declarado el CIF del Tenant propietario,
    /// que es el determinista de la siembra (<see cref="InboundDemoSeeder.CifDeTec"/> con su índice), y ningún otro Tenant de
    /// la siembra lo tiene, tampoco el Tenant TCE. Al declararlo debe coincidir con la única Empresa propia viva.
    /// </summary>
    [Fact]
    public async Task Solo_los_tres_Tenants_TEC_tienen_CIF_del_Tenant_propietario_y_es_el_determinista_de_la_siembra()
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var declarados = await bootstrap.CifsPropietarioTenant
            .Join(bootstrap.Tenants.IgnoreQueryFilters(), c => c.TenantId, t => t.Id, (c, t) => new { t.Nombre, c.TenantId, c.Cif })
            .ToListAsync();

        declarados.Select(d => d.Nombre).Should().BeEquivalentTo(ParticipanteTecDemoSeeder.NombresTenantsTec);
        foreach (var declarado in declarados)
        {
            var propia = await EnTenantAsync(declarado.Nombre, db => db.Empresas.Where(e => e.EsPropia).Select(e => e.Cif).SingleAsync());
            declarado.Cif.Should().Be(propia);
            var indice = InboundDemoSeeder.TenantsTec.Single(t => t.NombreTenant == declarado.Nombre).Indice;
            declarado.Cif.Should().Be(
                CaeManager.Domain.Common.ValidadorIdentificacion.Normalizar(InboundDemoSeeder.CifDeTec(indice)), declarado.Nombre);
        }
    }

    private async Task<List<string>> MarcadosAsync()
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        return await bootstrap.Tenants.IgnoreQueryFilters().Where(t => t.EsParticipanteTec).Select(t => t.Nombre).ToListAsync();
    }

    [Fact]
    public async Task La_Gestora_CAE_del_Tenant_TCE_tiene_la_cartera_del_Tenant_entero()
    {
        var gestoraId = await UsuarioIdAsync(InboundDemoSeeder.EmailGestoraTce);

        var carteras = await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, db =>
            db.AsignacionesCartera.CountAsync(a => a.UsuarioId == gestoraId && a.Estado == EstadoAsignacion.Vigente));

        carteras.Should().Be(1);
    }

    [Theory]
    [InlineData(InboundDemoSeeder.NombreTenantMoncayo, InboundDemoSeeder.EmailUsuarioMoncayo)]
    [InlineData(InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.EmailUsuarioRibera)]
    [InlineData(InboundDemoSeeder.NombreTenantSomontano, InboundDemoSeeder.EmailUsuarioSomontano)]
    public async Task Cada_Tenant_TEC_tiene_su_Usuario_unico_con_2FA_y_su_documentacion(string nombreTenant, string email)
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var tenantId = (await IdsAsync(nombreTenant)).Single();
        var usuarios = await bootstrap.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId).ToListAsync();
        usuarios.Should().ContainSingle().Which.Should().Match<ApplicationUser>(u => u.Email == email && u.TwoFactorEnabled);

        var (propias, trabajadores, documentos) = await EnTenantAsync(nombreTenant, async db =>
            (await db.Empresas.CountAsync(e => e.EsPropia), await db.Trabajadores.CountAsync(), await db.Documentos.CountAsync()));
        propias.Should().Be(1);
        trabajadores.Should().Be(3);
        documentos.Should().Be(9);
    }

    /// <summary>
    /// La lectura de B-09a2 que la cola de validación del Tenant TCE exige y la siembra deja en Montajes Moncayo: su
    /// consentimiento único sin revocar, la confirmación vigente del Tenant TCE y la asignación de sus Trabajadores al contrato
    /// y a su Centro (dos vigentes al Activo y una retirada al Finalizado), sin autorizaciones de lectura M1.
    /// </summary>
    [Fact]
    public async Task Montajes_Moncayo_consiente_la_lectura_asigna_dos_Trabajadores_al_contrato_activo_y_retiro_el_del_finalizado()
    {
        var tceId = (await IdsAsync(InboundDemoSeeder.NombreTenantTce)).Single();
        var usuarioId = await UsuarioIdAsync(InboundDemoSeeder.EmailUsuarioMoncayo);
        var contratos = await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, db =>
            db.ContratosAcceso.Where(c => c.Notas != null).Select(c => new { c.Notas, c.Id, c.CentroId })
                .ToDictionaryAsync(c => c.Notas!, c => (c.Id, c.CentroId)));
        var activo = contratos[InboundDemoSeeder.Contratos.MoncayoActivo];
        var finalizado = contratos[InboundDemoSeeder.Contratos.MoncayoFinalizado];

        var trabajadoresActivos = await EnTenantAsync(InboundDemoSeeder.NombreTenantMoncayo, async db =>
        {
            var consentimiento = await db.ConsentimientosLecturaDocumental.SingleAsync();
            consentimiento.EstaRevocado.Should().BeFalse();
            consentimiento.OtorgadoPorUsuarioId.Should().Be(usuarioId, "lo da el Usuario único, el Administrador del Tenant TEC");
            consentimiento.VersionTexto.Should().Be(InboundDemoSeeder.VersionTextoConsentimiento);

            var confirmacion = await db.ConfirmacionesTenantTce.SingleAsync();
            confirmacion.TenantTceId.Should().Be(tceId);
            confirmacion.Estado.Should().Be(EstadoConfirmacionTenantTce.Confirmado);
            confirmacion.SustituidaEnUtc.Should().BeNull();

            var asignaciones = await db.AsignacionesTrabajadorContratoAcceso.ToListAsync();
            asignaciones.Should().HaveCount(3).And.OnlyContain(a => a.TenantTceId == tceId && a.AsignadaPorUsuarioId == usuarioId);

            var alActivo = asignaciones.Where(a => a.ContratoAccesoId == activo.Id).ToList();
            alActivo.Should().HaveCount(2).And.OnlyContain(a => a.EstaVigente && a.CentroId == activo.CentroId
                && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada);
            alActivo.Select(a => a.TrabajadorId).Should().OnlyHaveUniqueItems();

            var alFinalizado = asignaciones.Single(a => a.ContratoAccesoId == finalizado.Id);
            alFinalizado.EstaVigente.Should().BeFalse("la obra del contrato Finalizado terminó");
            alFinalizado.RetiradaPorUsuarioId.Should().Be(usuarioId);
            alFinalizado.RetiradaEnUtc.Should().NotBeNull();
            alFinalizado.FinPorCierre.Should().BeNull("B095 conserva la retirada anterior al cierre");
            alFinalizado.CentroId.Should().Be(finalizado.CentroId);
            alActivo.Select(a => a.TrabajadorId).Should().NotContain(alFinalizado.TrabajadorId);

            (await db.AutorizacionesLecturaDocumental.AnyAsync()).Should().BeFalse();
            (await db.AutorizacionesLecturaTrabajadores.AnyAsync()).Should().BeFalse();
            return alActivo.Select(a => a.TrabajadorId).ToArray();
        });

        var tecId = (await IdsAsync(InboundDemoSeeder.NombreTenantMoncayo)).Single();
        var administrador = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tecId, papel: PapelActivo.TenantDeOrigen);
        await using (var tec = ContextoConUsuario(fixture.Arnes, tecId, administrador))
        {
            var autorizacion = new AutorizacionInbound(administrador);
            var menu = new TieneContratoAccesoVinculadoQueryHandler(new LectorContratosVinculadosTecEnBase(tec), autorizacion, tec);
            (await menu.Handle(new TieneContratoAccesoVinculadoQuery(), CancellationToken.None)).Should().BeTrue();

            var consulta = new ObtenerRequerimientosTecQueryHandler(
                new LectorRequerimientosTecEnBase(tec), tec, tec, tec, tec, tec, tec, administrador,
                autorizacion, new LectorVeredictosTecEnBase(tec));
            var requerimientos = await consulta.Handle(new ObtenerRequerimientosTecQuery(), CancellationToken.None);
            requerimientos.Should().OnlyContain(r => r.ContratoAccesoId == activo.Id);
            requerimientos.Should().Contain(r => r.Sujeto == SujetoRequerimientoTec.Empresa);
            requerimientos.Where(r => r.Sujeto == SujetoRequerimientoTec.Trabajador).Select(r => r.SujetoId).Distinct()
                .Should().BeEquivalentTo(trabajadoresActivos);
        }

        var gestora = new CurrentUserServiceFalso(await UsuarioIdAsync(InboundDemoSeeder.EmailGestoraTce),
            Roles.GestorCae, tceId, papel: PapelActivo.TenantDeOrigen);
        await using (var tce = ContextoConUsuario(fixture.Arnes, tceId, gestora))
        {
            var lector = new LectorDocumentosInboundEnBase(tce);
            var documentos = await lector.DocumentosAutorizadosAsync(activo.Id);
            // De los dos Trabajadores confirmados se leen dos Formaciones PRL, una Entrega de EPI y los dos certificados de
            // aptitud, que nacen marcados «solo conclusión de aptitud» (Chris, 2026-12-19).
            documentos.Should().HaveCount(8, "se leen tres documentos de la Empresa propia y cinco de los dos Trabajadores confirmados");
            documentos.Count(d => d.TrabajadorId == null).Should().Be(3);
            documentos.Where(d => d.TipoDocumentoNombre == "Certificado de aptitud médica").Should().HaveCount(2)
                .And.OnlyContain(d => d.SoloConclusionAptitud);
            documentos.Count(d => d.SoloConclusionAptitud).Should().Be(2);
            documentos.Where(d => d.TrabajadorId != null).Select(d => d.TrabajadorId!.Value).Distinct()
                .Should().BeEquivalentTo(trabajadoresActivos);
            (await lector.DocumentosAutorizadosAsync(finalizado.Id)).Should().BeEmpty();
        }

        foreach (var otro in new[] { InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.NombreTenantSomontano })
            (await EnTenantAsync(otro, async db => new[]
            {
                await db.ConsentimientosLecturaDocumental.CountAsync(),
                await db.ConfirmacionesTenantTce.CountAsync(),
                await db.AsignacionesTrabajadorContratoAcceso.CountAsync(),
                await db.AutorizacionesLecturaDocumental.CountAsync(),
            })).Should().OnlyContain(n => n == 0, $"{otro} no consiente ninguna lectura ni concede autorizaciones M1");
        (await EnTenantAsync(InboundDemoSeeder.NombreTenantTce, db => db.AutorizacionesLecturaDocumental.CountAsync()))
            .Should().Be(0, "el Tenant TCE no concede autorizaciones M1");
    }

    [Fact]
    public async Task Ningun_correo_sembrado_es_entregable()
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var tenants = await IdsAsync([.. InboundDemoSeeder.NombresTenants]);
        tenants.Should().HaveCount(4);

        (await bootstrap.Users.IgnoreQueryFilters().Where(u => tenants.Contains(u.TenantId)).Select(u => u.Email!).ToListAsync())
            .Should().HaveCount(5).And.OnlyContain(e => e.EndsWith("@caemanager.local"));
    }

    /// <summary>
    /// Ni filas nuevas ni UPDATE: además de contar filas, compara los sellos de concurrencia de las cuentas y el estado de
    /// revocación o retirada del consentimiento, la confirmación y las asignaciones, y cuenta el registro de auditoría de los cuatro Tenants, que recoge cualquier escritura auditada.
    /// </summary>
    [Fact]
    public async Task Una_segunda_siembra_no_escribe_nada()
    {
        var antes = await ContarAsync();
        antes["Autorizaciones"].Should().Be(0);
        antes["AutorizacionesTrabajador"].Should().Be(0);
        var sellosAntes = await SellosAsync();
        await fixture.SembrarAsync();
        (await ContarAsync()).Should().BeEquivalentTo(antes);
        (await SellosAsync()).Should().BeEquivalentTo(sellosAntes);
    }

    /// <summary>
    /// Cada Documento del Tenant TEC Montajes Moncayo (los tres de Empresa y los seis de Trabajador) lleva un PDF de prueba
    /// en la carpeta de su Tenant, con el texto de la constante: el de la aptitud médica, solo la conclusión.
    /// </summary>
    [Fact]
    public async Task Cada_Documento_del_Tenant_TEC_Moncayo_lleva_un_PDF_de_prueba_en_su_carpeta()
    {
        var moncayoId = (await IdsAsync(InboundDemoSeeder.NombreTenantMoncayo)).Single();
        var documentos = await EnTenantAsync(InboundDemoSeeder.NombreTenantMoncayo, async db =>
        {
            var tipos = await db.TiposDocumento.ToDictionaryAsync(t => t.Id, t => t.Nombre);
            return (await db.Documentos.ToListAsync()).Select(d => (d.ArchivoUrl, Tipo: tipos[d.TipoDocumentoId])).ToList();
        });

        documentos.Should().HaveCount(9, "control: se miran los nueve Documentos sembrados, no un conjunto vacío");
        documentos.Should().OnlyContain(d => d.ArchivoUrl != null, "MEDIDO: ningún Documento de Moncayo nace sin archivo");
        documentos.Select(d => d.ArchivoUrl!).Should().OnlyHaveUniqueItems("cada Documento tiene su propio fichero");

        foreach (var (clave, tipo) in documentos.Select(d => (d.ArchivoUrl!, d.Tipo)))
        {
            clave.Should().StartWith($"{moncayoId:N}/", "el fichero se guarda en la carpeta del Tenant propietario");
            clave.Should().EndWith(".pdf");

            var bytes = fixture.Almacen.Archivos[clave];
            Encoding.Latin1.GetString(bytes, 0, 5).Should().Be("%PDF-");
            var texto = tipo == "Certificado de aptitud médica" ? InboundDemoPdf.TextoDeAptitud : InboundDemoPdf.TextoGeneral;
            Encoding.Latin1.GetString(bytes).Should().Contain($"({texto}) Tj");
        }

        documentos.Count(d => fixture.Almacen.Archivos[d.ArchivoUrl!].AsSpan().SequenceEqual(InboundDemoPdf.Generar(InboundDemoPdf.TextoDeAptitud)))
            .Should().Be(2, "los dos certificados de aptitud médica sembrados solo dicen «Apto»");
    }

    [Fact]
    public async Task Los_Tenants_TEC_sin_autorizacion_de_lectura_no_llevan_archivos()
    {
        foreach (var otro in new[] { InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.NombreTenantSomontano })
            (await EnTenantAsync(otro, db => db.Documentos.CountAsync(d => d.ArchivoUrl != null))).Should().Be(0, otro);

        var moncayoId = (await IdsAsync(InboundDemoSeeder.NombreTenantMoncayo)).Single();
        fixture.Almacen.Archivos.Keys.Should().OnlyContain(k => k.StartsWith($"{moncayoId:N}/"), "ningún fichero cae en otra carpeta");
    }

    /// <summary>La siembra sigue sin crear Evidencias: las crea la validación en directo del Gestor CAE.</summary>
    [Fact]
    public async Task La_siembra_no_crea_Evidencias_Inbound()
    {
        (await ContarAsync())["EvidenciasInbound"].Should().Be(0);
    }

    /// <summary>Una segunda pasada ni escribe un fichero más ni cambia la clave de ninguno.</summary>
    [Fact]
    public async Task Una_segunda_siembra_no_duplica_archivos()
    {
        var clavesAntes = fixture.Almacen.Archivos.Keys.Order().ToList();
        var referenciasAntes = await EnTenantAsync(InboundDemoSeeder.NombreTenantMoncayo, db =>
            db.Documentos.Select(d => d.ArchivoUrl!).OrderBy(c => c).ToListAsync());
        var llamadasAntes = fixture.Almacen.Llamadas;

        await fixture.SembrarAsync();

        fixture.Almacen.Archivos.Keys.Order().Should().Equal(clavesAntes);
        fixture.Almacen.Llamadas.Should().Be(llamadasAntes, "una segunda pasada no toca el almacén");
        (await EnTenantAsync(InboundDemoSeeder.NombreTenantMoncayo, db =>
            db.Documentos.Select(d => d.ArchivoUrl!).OrderBy(c => c).ToListAsync())).Should().Equal(referenciasAntes);
        clavesAntes.Should().HaveCount(9);
    }

    private async Task<Dictionary<Guid, string>> SellosAsync()
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var tenants = await IdsAsync([.. InboundDemoSeeder.NombresTenants]);
        var cuentas = await bootstrap.Users.IgnoreQueryFilters().Where(u => tenants.Contains(u.TenantId))
            .Select(u => new { u.Id, Sello = u.ConcurrencyStamp + "|" + u.SecurityStamp + "|" + u.TwoFactorEnabled }).ToListAsync();
        var consentimientos = await bootstrap.ConsentimientosLecturaDocumental.IgnoreQueryFilters().Where(c => tenants.Contains(c.TenantId))
            .Select(c => new { c.Id, Sello = "consentimiento|" + c.RevocadoEnUtc }).ToListAsync();
        var asignaciones = await bootstrap.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters().Where(a => tenants.Contains(a.TenantId))
            .Select(a => new { a.Id, Sello = "asignacion|" + a.RetiradaEnUtc }).ToListAsync();
        var confirmaciones = await bootstrap.ConfirmacionesTenantTce.IgnoreQueryFilters().Where(c => tenants.Contains(c.TenantId))
            .Select(c => new { c.Id, Sello = "confirmacion|" + c.SustituidaEnUtc }).ToListAsync();
        return cuentas.Select(c => (c.Id, c.Sello))
            .Concat(consentimientos.Select(c => (c.Id, c.Sello)))
            .Concat(confirmaciones.Select(c => (c.Id, c.Sello)))
            .Concat(asignaciones.Select(a => (a.Id, a.Sello)))
            .ToDictionary(x => x.Id, x => x.Sello!);
    }

    private async Task<Dictionary<string, int>> ContarAsync()
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var tenants = await IdsAsync([.. InboundDemoSeeder.NombresTenants]);
        return new Dictionary<string, int>
        {
            ["ProductosContratados"] = await bootstrap.ProductosContratados.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Auditoria"] = await bootstrap.RegistrosAuditoria.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Requisitos"] = await bootstrap.PlantillasRequisitos.IgnoreQueryFilters().Where(e => tenants.Contains(e.TenantId)).SelectMany(p => p.Requisitos).CountAsync(),
            ["Operaciones"] = await bootstrap.AsignacionesOperacion.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.PropietarioTenantId)),
            ["Tenants"] = tenants.Count,
            ["Usuarios"] = await bootstrap.Users.IgnoreQueryFilters().CountAsync(u => tenants.Contains(u.TenantId)),
            ["Empresas"] = await bootstrap.Empresas.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Centros"] = await bootstrap.Centros.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Trabajadores"] = await bootstrap.Trabajadores.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Documentos"] = await bootstrap.Documentos.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["EvidenciasInbound"] = await bootstrap.EvidenciasInbound.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["ContratosAcceso"] = await bootstrap.ContratosAcceso.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["HistorialVigencia"] = await bootstrap.HistorialVigenciaContratos.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Plantillas"] = await bootstrap.PlantillasRequisitos.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Autorizaciones"] = await bootstrap.AutorizacionesLecturaDocumental.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["AutorizacionesTrabajador"] = await bootstrap.AutorizacionesLecturaTrabajadores.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["ConsentimientosLectura"] = await bootstrap.ConsentimientosLecturaDocumental.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["ConfirmacionesTenantTce"] = await bootstrap.ConfirmacionesTenantTce.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["AsignacionesTrabajadorContrato"] = await bootstrap.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.TenantId)),
            ["Carteras"] = await bootstrap.AsignacionesCartera.IgnoreQueryFilters().CountAsync(e => tenants.Contains(e.PropietarioTenantId)),
        };
    }

    private async Task<List<Guid>> IdsAsync(params string[] nombres)
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        return await bootstrap.Tenants.Where(t => nombres.Contains(t.Nombre)).Select(t => t.Id).ToListAsync();
    }

    private async Task<Guid> UsuarioIdAsync(string email)
    {
        await using var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        return await bootstrap.Users.IgnoreQueryFilters().Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
    }

    // Las funciones de lectura requieren una sesión firmada con usuario. El arranque ordinario carece de ella.
    private static CaeManagerDbContext ContextoConUsuario(ArnesDeArranqueRuntime arnes, Guid tenantId, CurrentUserServiceFalso usuario)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(
            new TenantSelladoInterceptor(tenant),
            new TenantRlsConnectionInterceptor(tenant, arnes.Servicios.GetRequiredService<IClienteActivoSeleccionado>(),
                usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
            new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Lee como cae_app_runtime dentro del ámbito del Tenant: lo que no sea de ese Tenant no se ve.</summary>
    private async Task<T> EnTenantAsync<T>(string nombreTenant, Func<CaeManagerDbContext, Task<T>> leer)
    {
        var tenantId = (await IdsAsync(nombreTenant)).Single();
        using var ambito = fixture.Arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        using (AmbitoTenantExplicito.Establecer(tenantId))
            return await leer(contexto);
    }
}

/// <summary>
/// <b>La retirada del Tenant TEC de la siembra se lleva la lectura de B-09a2</b>, en una base aparte (retira un Tenant, así que
/// no comparte la del resto de pruebas de la siembra). El consentimiento, la confirmación y las asignaciones son
/// <c>EntidadConTenant</c>: las alcanza el barrido genérico de <see cref="RetiradaTenantDemoService"/>, y las asignaciones
/// tienen FK compuesta Restrict hacia los Trabajadores, que caen en el mismo guardado. Ni las tres tablas ni su FK bloquean la
/// retirada, y los otros Tenants TEC conservan lo suyo.
/// </summary>
public class InboundDemoSeederRetiradaTests(InboundDemoSeederFixture fixture) : IClassFixture<InboundDemoSeederFixture>
{
    [Fact]
    public async Task Retirar_el_Tenant_TEC_borra_su_consentimiento_su_confirmacion_y_sus_asignaciones_sin_chocar_con_la_FK()
    {
        Guid moncayoId, riberaId;
        await using (var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear())
        {
            moncayoId = await bootstrap.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
            riberaId = await bootstrap.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantRibera).Select(t => t.Id).SingleAsync();

            (await bootstrap.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters().CountAsync(a => a.TenantId == moncayoId))
                .Should().Be(3, "MEDIDO antes de retirar: la siembra deja sus tres asignaciones");
        }

        using (var ambito = fixture.Arnes.Servicios.CreateScope())
        await using (var bootstrap = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear())
        {
            var validado = await RetiradaTenantDemoService.ValidarTenantRetirableAsync(
                ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), moncayoId);
            var retirar = () => RetiradaTenantDemoService.RetirarAsync(bootstrap, validado, NullLogger.Instance);
            await retirar.Should().NotThrowAsync();
        }

        await using var lectura = fixture.Arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        (await lectura.ConsentimientosLecturaDocumental.IgnoreQueryFilters().CountAsync(c => c.TenantId == moncayoId)).Should().Be(0);
        (await lectura.ConfirmacionesTenantTce.IgnoreQueryFilters().CountAsync(c => c.TenantId == moncayoId)).Should().Be(0);
        (await lectura.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters().CountAsync(a => a.TenantId == moncayoId)).Should().Be(0);
        (await lectura.Trabajadores.IgnoreQueryFilters().CountAsync(t => t.TenantId == moncayoId)).Should().Be(0);
        (await lectura.Trabajadores.IgnoreQueryFilters().CountAsync(t => t.TenantId == riberaId)).Should().Be(3, "el otro Tenant TEC no se toca");
    }
}

/// <summary>
/// <b>Lo que acota las dos siembras cuando el Tenant no es suyo</b>, en una base aparte: la línea Inbound con el rol
/// propietario no se escribe sin el Tenant TCE ni sobre uno sin el marcador de datos de demo, y la siembra Inbound se niega
/// antes de escribir una sola cuenta si uno de sus nombres lo ocupa un Tenant sin marcador.
/// </summary>
public sealed class InboundDemoSeederMarcadorTests : IAsyncLifetime
{
    private ArnesDeArranqueRuntime _arnes = null!;
    private IConfiguration _configuracion = null!;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true);
        _configuracion = new ConfigurationBuilder()
            .AddConfiguration(_arnes.Servicios.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { [InboundDemoSeeder.ClaveConfiguracion] = "true" })
            .Build();
    }

    public Task DisposeAsync() => _arnes.DisposeAsync().AsTask();

    [Fact]
    public async Task Sin_el_Tenant_TCE_o_sin_su_marcador_de_demo_ninguna_de_las_dos_siembras_escribe()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        await using var bootstrap = sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear();

        var sinTenant = () => LineaInboundDemoSeeder.SeedAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await sinTenant.Should().ThrowAsync<InvalidOperationException>().WithMessage("*necesita el Tenant*");

        // Un Tenant que se llama como el TCE de la siembra pero no lleva el marcador de datos de demo.
        var ajeno = new CaeManager.Domain.Tenants.Tenant(InboundDemoSeeder.NombreTenantTce, CaeManager.Domain.Tenants.PerfilVocabularioTenant.ClienteDirecto);
        using (AmbitoTenantExplicito.Establecer(ajeno.Id))
        {
            bootstrap.Tenants.Add(ajeno);
            await bootstrap.SaveChangesAsync();
        }

        var sinMarcador = () => LineaInboundDemoSeeder.SeedAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await sinMarcador.Should().ThrowAsync<InvalidOperationException>().WithMessage("*marcador de datos de demo*");

        var siembra = () => InboundDemoSeeder.SeedAsync(
            sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<IUserStore<ApplicationUser>>(), new AlmacenDeSiembraInboundEnMemoria(), _configuracion,
            EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await siembra.Should().ThrowAsync<InvalidOperationException>().WithMessage("*sin el marcador de datos de demo*");

        await using var lectura = sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        (await lectura.Users.IgnoreQueryFilters().CountAsync(u => u.Email!.EndsWith(".inbound@caemanager.local")))
            .Should().Be(0, "la siembra se niega antes de crear ninguna cuenta");
        (await lectura.ProductosContratados.IgnoreQueryFilters().CountAsync(p => p.TenantId == ajeno.Id)).Should().Be(0);
        (await lectura.Empresas.IgnoreQueryFilters().CountAsync(e => e.TenantId == ajeno.Id)).Should().Be(0);
        (await lectura.Tenants.CountAsync(t => InboundDemoSeeder.NombresTenants.Contains(t.Nombre))).Should().Be(1,
            "ni siquiera aprovisiona los Tenants TEC");

        // La retirada aplica la misma regla: un Tenant con el nombre de la siembra pero sin marcador podría ser real.
        var retirada = () => RetiradaTenantDemoService.ValidarTenantRetirableAsync(sp.GetRequiredService<CaeManagerDbContext>(), ajeno.Id);
        await retirada.Should().ThrowAsync<InvalidOperationException>().WithMessage("*NO lleva el marcador de datos de demo*");
    }

    /// <summary>
    /// El marcador de Tenant TEC participante, con el rol propietario, tampoco se pone sin los tres Tenants TEC de la siembra
    /// ni sobre uno que se llama como ellos pero no lleva el marcador de datos de demo: podría ser un Tenant real.
    /// </summary>
    [Fact]
    public async Task Sin_los_Tenants_TEC_o_sin_su_marcador_de_demo_no_se_marca_ninguno()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        await using var bootstrap = sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear();

        var sinTenants = () => ParticipanteTecDemoSeeder.SeedAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await sinTenants.Should().ThrowAsync<InvalidOperationException>().WithMessage("*necesita el Tenant*");

        // Un Tenant que se llama como el primer Tenant TEC de la siembra pero no lleva el marcador de datos de demo.
        var ajeno = new CaeManager.Domain.Tenants.Tenant(InboundDemoSeeder.NombreTenantMoncayo, CaeManager.Domain.Tenants.PerfilVocabularioTenant.ClienteDirecto);
        using (AmbitoTenantExplicito.Establecer(ajeno.Id))
        {
            bootstrap.Tenants.Add(ajeno);
            await bootstrap.SaveChangesAsync();
        }

        var sinMarcador = () => ParticipanteTecDemoSeeder.SeedAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await sinMarcador.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no tiene el marcador de datos de demo*");

        // El primer Tenant TEC ya cumple (existe y lleva el marcador de datos de demo) y faltan los otros dos: si las
        // comprobaciones fueran dentro del bucle que escribe, este quedaría marcado antes de que falle el segundo.
        using (AmbitoTenantExplicito.Establecer(ajeno.Id))
        {
            ajeno.MarcarDatosDemoCompletados();
            await bootstrap.SaveChangesAsync();
        }

        var faltanDos = () => ParticipanteTecDemoSeeder.SeedAsync(bootstrap, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await faltanDos.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*necesita el Tenant «{InboundDemoSeeder.NombreTenantRibera}»*");

        await using var lectura = sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        (await lectura.Tenants.CountAsync(t => t.EsParticipanteTec)).Should().Be(0,
            "se comprueban los tres Tenants antes de escribir en ninguno, aunque el primero ya cumpla");
    }
}

/// <summary>
/// <b>Lo que el revisor cambia desde la interfaz no tumba el arranque ni se vuelve a sembrar encima</b>, en una base aparte:
/// pasar a la Gestora CAE a otro rol, repetir las notas de un contrato de la siembra en otro y dar de baja un Trabajador.
/// </summary>
public sealed class InboundDemoSeederEdicionesTests : IAsyncLifetime
{
    private ArnesDeArranqueRuntime _arnes = null!;
    private IConfiguration _configuracion = null!;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true);
        _configuracion = new ConfigurationBuilder()
            .AddConfiguration(_arnes.Servicios.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { [InboundDemoSeeder.ClaveConfiguracion] = "true" })
            .Build();
    }

    public Task DisposeAsync() => _arnes.DisposeAsync().AsTask();

    private readonly AlmacenDeSiembraInboundEnMemoria _almacen = new();

    private async Task SembrarAsync(CancellationToken cancellationToken = default, ILogger? logger = null, bool seguroAntiguo = false)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        var db = sp.GetRequiredService<CaeManagerDbContext>();
        if (seguroAntiguo)
            InboundDemoAdministrativaFixture.SimularAltaAntigua(db);
        await InboundDemoSeeder.SeedAsync(
            db, sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<IUserStore<ApplicationUser>>(), _almacen, _configuracion, EntornoDePrueba.Desarrollo, logger ?? NullLogger.Instance,
            cancellationToken);
    }

    [Fact]
    public async Task Un_corte_tras_la_retirada_permite_finalizar_la_obra_sin_repetir_la_Asignacion()
    {
        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var sp = ambito.ServiceProvider;
            var db = sp.GetRequiredService<CaeManagerDbContext>();
            db.SavingChanges += (_, _) =>
            {
                if (db.ChangeTracker.Entries<ContratoAcceso>().Any(e =>
                        e.Entity.Notas == InboundDemoSeeder.Contratos.MoncayoFinalizado && e.Entity.FechaCierreReal != null))
                    throw new InvalidOperationException("Corte antes de guardar el cierre.");
            };
            var sembrar = () => InboundDemoSeeder.SeedAsync(
                db, sp.GetRequiredService<UserManager<ApplicationUser>>(), sp.GetRequiredService<IUserStore<ApplicationUser>>(),
                _almacen, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
            await sembrar.Should().ThrowAsync<InvalidOperationException>().WithMessage("Corte antes de guardar el cierre.");
        }

        var moncayoId = await IdDeMoncayoAsync();
        async Task<AsignacionTrabajadorContratoAcceso> RetiradaAsync()
        {
            using var ambito = _arnes.Servicios.CreateScope();
            using var tenant = AmbitoTenantExplicito.Establecer(moncayoId);
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            return await db.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.RetiradaEnUtc != null);
        }

        var retirada = await RetiradaAsync();
        await SembrarAsync();
        (await RetiradaAsync()).Id.Should().Be(retirada.Id);

        using var lectura = _arnes.Servicios.CreateScope();
        using var tce = AmbitoTenantExplicito.Establecer(retirada.TenantTceId);
        var contexto = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var obra = await contexto.ContratosAcceso.SingleAsync(c => c.Id == retirada.ContratoAccesoId);
        obra.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
        obra.FechaCierreReal.Should().Be(DateOnly.FromDateTime(retirada.RetiradaEnUtc!.Value));
        obra.FechaCierreReal.Should().Be(obra.FechaFin);
    }

    private async Task<Guid> IdDeMoncayoAsync()
    {
        await using var bootstrap = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        return await bootstrap.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
    }

    private async Task<Guid> SembrarComoEnLaVersionAntiguaAsync(bool seguroAntiguo = false)
    {
        await SembrarAsync(seguroAntiguo: seguroAntiguo);
        await using var db = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var tceId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantTce).Select(t => t.Id).SingleAsync();
        using var ambito = AmbitoTenantExplicito.Establecer(tceId);

        // Solo en esta base aislada: la demo antigua no tenía Empresa propia y el Cliente empresarial ocupaba su nombre.
        (await db.Empresas.Where(e => e.EsPropia).ExecuteDeleteAsync()).Should().Be(1);
        (await db.Empresas.Where(e => e.EsCritico != null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.RazonSocial, "Logística Delta Sur S.A."))).Should().Be(1);
        return tceId;
    }

    [Fact]
    public async Task En_Development_la_demo_antigua_recibe_la_Empresa_propia_y_conserva_el_seguro_especifico_y_las_plantillas_de_origen()
    {
        var tceId = await SembrarComoEnLaVersionAntiguaAsync(seguroAntiguo: true);
        await using var db = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        using var ambito = AmbitoTenantExplicito.Establecer(tceId);
        var empresas = db.Empresas.Where(e => !e.EsPropia).Select(e => new { e.Id, e.RazonSocial, e.Cif, e.Version });
        var centros = db.Centros.Select(c => new { c.Id, c.EmpresaId, c.Version });
        var contratos = db.ContratosAcceso.Select(c => new { c.Id, c.CentroId, c.ClienteEmpresarialId, c.EmpresaContratistaId });
        var plantillas = db.PlantillasRequisitos.Select(p => new { p.Id, p.CentroId, p.ClienteEmpresarialId });
        var anteriores = await empresas.ToListAsync();
        var centrosAntes = await centros.ToListAsync();
        var contratosAntes = await contratos.ToListAsync();
        var plantillasAntes = await plantillas.ToListAsync();
        var seguro = db.RequisitosPlantilla.Where(r => r.Criterio == "Cobertura mínima de 600.000 € por siniestro.");
        (await seguro.Select(r => r.AmbitoDocumento).SingleAsync()).Should().Be(AmbitoDocumentoRequisito.EspecificoTce);

        await SembrarAsync();

        (await seguro.Select(r => r.AmbitoDocumento).SingleAsync()).Should().Be(AmbitoDocumentoRequisito.EspecificoTce);
        var propia = await db.Empresas.SingleAsync(e => e.EsPropia);
        propia.RazonSocial.Should().Be("Logística Delta Sur, S.A.");
        propia.Cif.Should().NotBeNullOrEmpty();
        (await empresas.ToListAsync()).Should().BeEquivalentTo(anteriores);
        (await centros.ToListAsync()).Should().BeEquivalentTo(centrosAntes);
        (await contratos.ToListAsync()).Should().BeEquivalentTo(contratosAntes);
        (await plantillas.ToListAsync()).Should().BeEquivalentTo(plantillasAntes);

        await LineaInboundDemoSeeder.SeedAsync(db, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await ParticipanteTecDemoSeeder.SeedAsync(db, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await ConfirmacionAsignacionesDemoSeeder.SeedAsync(db, _configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
        await InboundDemoSeederTests.ComprobarNombreTceDesdeMoncayoAsync(_arnes, tceId, "Logística Delta Sur, S.A.");
    }

    [Theory]
    [InlineData(true, "el CIF está ocupado")]
    [InlineData(false, "las dos razones sociales están ocupadas")]
    public async Task La_reparacion_respeta_las_identidades_reservadas_por_una_baja(bool ocupaCif, string motivo)
    {
        var tceId = await SembrarComoEnLaVersionAntiguaAsync();
        await using var db = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        using var ambito = AmbitoTenantExplicito.Establecer(tceId);
        var baja = Empresa.CrearComoContraparte(ocupaCif ? "Empresa retirada S.A." : "Logística Delta Sur, S.A.",
            DatosPruebaSeeder.GenerarCifValido(ocupaCif ? 8_300_100 : 9_912_345));
        db.Empresas.Add(baja);
        await db.SaveChangesAsync();
        baja.MarcarComoEliminado(Guid.NewGuid());
        await db.SaveChangesAsync();
        var empresas = db.Empresas.IgnoreQueryFilters().Where(e => e.TenantId == tceId)
            .Select(e => new { e.Id, e.EsPropia, e.RazonSocial, e.Cif, e.EstaEliminado, e.Version });
        var antes = await empresas.ToListAsync();
        antes.Should().Contain(e => e.Id == baja.Id && e.EstaEliminado);
        var registro = new Inbound.LoggerQueCaptura();

        await SembrarAsync(logger: registro);

        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains(motivo));
        (await empresas.ToListAsync()).Should().BeEquivalentTo(antes);
    }

    [Fact]
    public async Task Repetir_la_reparacion_conserva_la_Empresa_propia_incluso_si_se_edito_su_razon_social()
    {
        var tceId = await SembrarComoEnLaVersionAntiguaAsync();
        await SembrarAsync();
        await using var db = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        using var ambito = AmbitoTenantExplicito.Establecer(tceId);
        var cifEditado = DatosPruebaSeeder.GenerarCifValido(9_912_345);
        (await db.Empresas.Where(e => e.EsPropia).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.RazonSocial, "Logística Delta Sur revisada S.A.")
            .SetProperty(e => e.Cif, cifEditado))).Should().Be(1);
        var empresas = db.Empresas.Select(e => new { e.Id, e.EsPropia, e.RazonSocial, e.Cif, e.Version });
        var antes = await empresas.ToListAsync();

        await SembrarAsync();

        (await empresas.ToListAsync()).Should().BeEquivalentTo(antes);
    }

    /// <summary>
    /// Si el guardado de la fila falla (aquí, una cancelación justo después de escribir el fichero), el fichero recién
    /// escrito se retira: no queda huérfano en la carpeta del Tenant TEC y el Documento sigue sin archivo.
    /// </summary>
    [Fact]
    public async Task Si_el_guardado_falla_el_fichero_recien_escrito_se_retira()
    {
        await SembrarAsync();
        var moncayoId = await IdDeMoncayoAsync();

        Guid sinArchivo;
        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            using (AmbitoTenantExplicito.Establecer(moncayoId))
            {
                sinArchivo = await db.Documentos.Select(d => d.Id).FirstAsync();
                await db.Documentos.Where(d => d.Id == sinArchivo).ExecuteUpdateAsync(s => s.SetProperty(d => d.ArchivoUrl, (string?)null));
            }
        }

        var clavesAntes = _almacen.Archivos.Keys.ToHashSet();
        using var cts = new CancellationTokenSource();
        _almacen.AlGuardar = cts.Cancel;

        var sembrar = () => SembrarAsync(cts.Token);
        await sembrar.Should().ThrowAsync<OperationCanceledException>();

        _almacen.AlGuardar = null;
        _almacen.Archivos.Keys.Should().BeEquivalentTo(clavesAntes, "el fichero que se escribió antes del fallo se retiró");

        using var ambito2 = _arnes.Servicios.CreateScope();
        var db2 = ambito2.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        using (AmbitoTenantExplicito.Establecer(moncayoId))
            (await db2.Documentos.Where(d => d.Id == sinArchivo).Select(d => d.ArchivoUrl).SingleAsync()).Should().BeNull();
    }

    /// <summary>
    /// Regla declarada: «sin archivo» es «sin el PDF de prueba», salvo en un Documento anonimizado, cuyo archivo se retiró
    /// a propósito y no se repone.
    /// </summary>
    [Fact]
    public async Task Un_Documento_anonimizado_no_recupera_archivo()
    {
        await SembrarAsync();
        var moncayoId = await IdDeMoncayoAsync();

        Guid anonimizado;
        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            using (AmbitoTenantExplicito.Establecer(moncayoId))
            {
                var documento = await db.Documentos.FirstAsync();
                anonimizado = documento.Id;
                documento.Anonimizar(DateTime.UtcNow);
                await db.SaveChangesAsync();
            }
        }

        var ficherosAntes = _almacen.Archivos.Count;
        await SembrarAsync();

        using var ambito2 = _arnes.Servicios.CreateScope();
        var db2 = ambito2.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        using (AmbitoTenantExplicito.Establecer(moncayoId))
            (await db2.Documentos.Where(d => d.Id == anonimizado).Select(d => d.ArchivoUrl).SingleAsync()).Should().BeNull("un Documento anonimizado no recibe el PDF de prueba");
        _almacen.Archivos.Should().HaveCount(ficherosAntes, "no se escribe ningún fichero nuevo");
    }

    /// <summary>
    /// Un Documento vivo de Montajes Moncayo sin archivo (una base sembrada antes de este paso) recibe el suyo en la siguiente
    /// pasada, y los que ya lo tienen, ni su clave ni su fichero cambian.
    /// </summary>
    [Fact]
    public async Task Un_Documento_sin_archivo_recibe_su_PDF_y_los_demas_no_se_tocan()
    {
        await SembrarAsync();

        Guid moncayoId;
        await using (var bootstrap = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear())
            moncayoId = await bootstrap.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();

        async Task<Dictionary<Guid, string?>> ReferenciasAsync()
        {
            using var ambito = _arnes.Servicios.CreateScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            using (AmbitoTenantExplicito.Establecer(moncayoId))
                return await db.Documentos.ToDictionaryAsync(d => d.Id, d => d.ArchivoUrl);
        }

        var antes = await ReferenciasAsync();
        antes.Should().HaveCount(9).And.OnlyContain(r => r.Value != null);
        var sinArchivo = antes.Keys.First();

        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            using (AmbitoTenantExplicito.Establecer(moncayoId))
                await db.Documentos.Where(d => d.Id == sinArchivo).ExecuteUpdateAsync(s => s.SetProperty(d => d.ArchivoUrl, (string?)null));
        }

        var ficherosAntes = _almacen.Archivos.Count;
        await SembrarAsync();

        var despues = await ReferenciasAsync();
        despues[sinArchivo].Should().NotBeNullOrEmpty().And.NotBe(antes[sinArchivo], "recibe un fichero nuevo, el viejo ya no cuelga de ningún Documento");
        foreach (var (id, clave) in antes.Where(r => r.Key != sinArchivo))
            despues[id].Should().Be(clave, "un Documento que ya tenía archivo no se toca");
        _almacen.Archivos.Should().HaveCount(ficherosAntes + 1, "un solo fichero nuevo");
    }

    [Fact]
    public async Task Tras_editar_desde_la_interfaz_otra_siembra_no_lanza_ni_repone_nada()
    {
        await SembrarAsync();

        Guid tceId, moncayoId;
        await using (var bootstrap = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear())
        {
            tceId = await bootstrap.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantTce).Select(t => t.Id).SingleAsync();
            moncayoId = await bootstrap.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
        }

        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var sp = ambito.ServiceProvider;
            var db = sp.GetRequiredService<CaeManagerDbContext>();
            var usuarios = sp.GetRequiredService<UserManager<ApplicationUser>>();

            using (AmbitoTenantExplicito.Establecer(tceId))
            {
                // La Gestora CAE pasa a Coordinadora CAE.
                var gestora = (await usuarios.FindByEmailAsync(InboundDemoSeeder.EmailGestoraTce))!;
                (await usuarios.RemoveFromRoleAsync(gestora, Roles.GestorCae)).Succeeded.Should().BeTrue();
                (await usuarios.AddToRoleAsync(gestora, Roles.CoordinadorCae)).Succeeded.Should().BeTrue();

                // Un contrato nuevo con las mismas notas que uno de la siembra.
                var original = await db.ContratosAcceso.SingleAsync(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo);
                db.ContratosAcceso.Add(ContratoAcceso.Crear(
                    original.ClienteEmpresarialId, original.CentroId, original.EmpresaContratistaId,
                    DiaDeNegocio.Hoy(), null, InboundDemoSeeder.Contratos.MoncayoActivo));
                await db.SaveChangesAsync();
            }

            using (AmbitoTenantExplicito.Establecer(moncayoId))
            {
                var trabajador = await db.Trabajadores.OrderBy(t => t.Dni).FirstAsync();
                trabajador.MarcarComoEliminado(Guid.NewGuid());
                await db.SaveChangesAsync();
            }
        }

        var resembrar = () => SembrarAsync();
        await resembrar.Should().NotThrowAsync();

        // Después, el revisor corrige los DNI de los Trabajadores del Tenant TEC (los de la siembra quedan libres en el índice
        // único) y da de baja todo: la guarda cuenta las bajas y no vuelve a sembrar encima. Sin cambiar los DNI, la guarda
        // anterior chocaba con el índice y el test pasaría igual.
        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            using (AmbitoTenantExplicito.Establecer(moncayoId))
            {
                await db.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == moncayoId)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.Dni, t => "X" + t.Dni));
                foreach (var t in await db.Trabajadores.ToListAsync())
                    t.MarcarComoEliminado(Guid.NewGuid());
                foreach (var d in await db.Documentos.ToListAsync())
                    d.MarcarComoEliminado(Guid.NewGuid());
                await db.SaveChangesAsync();
                (await db.Trabajadores.AnyAsync() || await db.Documentos.AnyAsync()).Should().BeFalse("MEDIDO: no queda nada visible");
            }
        }

        await resembrar.Should().NotThrowAsync();

        await using var lectura = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        (await lectura.ContratosAcceso.IgnoreQueryFilters().CountAsync(c => c.TenantId == tceId)).Should().Be(8, "los siete de la siembra y el del revisor");
        (await lectura.AsignacionesCartera.IgnoreQueryFilters().CountAsync(a => a.PropietarioTenantId == tceId)).Should().Be(1,
            "la cartera de la Gestora CAE no se vuelve a emitir");
        (await lectura.Trabajadores.IgnoreQueryFilters().CountAsync(t => t.TenantId == moncayoId)).Should().Be(3, "los dados de baja no se reponen");
        (await lectura.Documentos.IgnoreQueryFilters().CountAsync(d => d.TenantId == moncayoId)).Should().Be(9, "los dados de baja no se reponen");
        (await lectura.ConsentimientosLecturaDocumental.IgnoreQueryFilters().CountAsync(c => c.TenantId == moncayoId)).Should().Be(1);
        (await lectura.ConfirmacionesTenantTce.IgnoreQueryFilters().CountAsync(c => c.TenantId == moncayoId)).Should().Be(1);
        (await lectura.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters().CountAsync(a => a.TenantId == moncayoId)).Should().Be(3);
    }

    [Fact]
    public async Task Una_cuenta_que_una_pasada_cortada_dejo_sin_rol_se_completa_y_la_cartera_se_emite()
    {
        // El corte entre el alta de la cuenta de la Gestora CAE y la de su rol: el Tenant TCE ya existe con su marcador y la
        // cuenta, sin ningún rol.
        // Se aprovisiona como lo hace la siembra: marcador, parámetros y catálogo de Tipos de documento en el mismo guardado.
        Guid tceId;
        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var sp = ambito.ServiceProvider;
            tceId = await DelegacionDemoSeeder.AprovisionarTenantAsync(
                sp.GetRequiredService<CaeManagerDbContext>(), InboundDemoSeeder.NombreTenantTce,
                CaeManager.Domain.Tenants.PerfilVocabularioTenant.ClienteDirecto, NullLogger.Instance, CancellationToken.None,
                esOperadorCaeExterno: false, marcarComoDemo: true, sinTiposDeSalud: false);

            var usuarios = sp.GetRequiredService<UserManager<ApplicationUser>>();
            using (AmbitoTenantExplicito.Establecer(tceId))
            {
                var cuenta = new ApplicationUser
                {
                    UserName = InboundDemoSeeder.EmailGestoraTce,
                    Email = InboundDemoSeeder.EmailGestoraTce,
                    NombreCompleto = "Gestora CAE cortada (Inbound demo)",
                    EmailConfirmed = true,
                    TenantId = tceId,
                };
                (await usuarios.CreateAsync(cuenta, CredencialesDemo.Resolver(_configuracion, EntornoDePrueba.Desarrollo).Contrasena))
                    .Succeeded.Should().BeTrue();
            }
        }

        var sembrar = () => SembrarAsync();
        await sembrar.Should().NotThrowAsync();

        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            using (AmbitoTenantExplicito.Establecer(tceId))
            {
                var gestora = (await usuarios.FindByEmailAsync(InboundDemoSeeder.EmailGestoraTce))!;
                (await usuarios.GetRolesAsync(gestora)).Should().Equal(Roles.GestorCae);
                (await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().AceptacionesTerminos
                    .CountAsync(a => a.UsuarioId == gestora.Id)).Should().Be(1, "la cuenta cortada recibe también la aceptación de términos");
            }
        }

        await using var lectura = _arnes.Servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        (await lectura.AsignacionesCartera.IgnoreQueryFilters().CountAsync(a => a.PropietarioTenantId == tceId)).Should().Be(1);
        (await lectura.HistorialVigenciaContratos.IgnoreQueryFilters().AnyAsync(h => h.TenantId == tceId)).Should().BeTrue();
    }
}

/// <summary>La guarda de <see cref="InboundDemoSeeder"/>, sin base de datos: decide antes de leer o escribir nada.</summary>
public class InboundDemoSeederArranqueTests
{
    [Theory]
    [InlineData("Production", true, true, "*solo puede activarse en Development*")]
    [InlineData("Staging", true, true, "*solo puede activarse en Development*")]
    [InlineData("Development", true, true, null)]
    [InlineData("Production", false, true, null)]
    [InlineData("Production", true, false, null)]
    public void La_guarda_rechaza_todo_entorno_que_no_sea_Development_y_es_inerte_sin_las_claves(
        string entorno, bool datosPrueba, bool inbound, string? mensajeEsperado)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = datosPrueba.ToString(),
            [InboundDemoSeeder.ClaveConfiguracion] = inbound.ToString()
        }).Build();

        var llamada = () => InboundDemoSeeder.RechazarFueraDeDevelopment(configuracion, new EntornoDePrueba(entorno));

        if (mensajeEsperado is null)
            llamada.Should().NotThrow();
        else
            llamada.Should().Throw<InvalidOperationException>().WithMessage(mensajeEsperado);
    }

    [Fact]
    public async Task Fuera_de_Development_la_siembra_lanza_antes_de_escribir_nada()
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = "true",
            [InboundDemoSeeder.ClaveConfiguracion] = "true"
        }).Build();

        var almacen = new AlmacenDeSiembraInboundEnMemoria();
        var siembra = () => InboundDemoSeeder.SeedAsync(
            dbContext: null!, userManager: null!, userStore: null!, almacen, configuracion, new EntornoDePrueba("Staging"), NullLogger.Instance);

        await siembra.Should().ThrowAsync<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");
        almacen.Llamadas.Should().Be(0, "ni un fichero antes de rechazar el entorno");
    }

    /// <summary>
    /// Los PDF de prueba solo existen con las dos claves: sin <c>DatosPrueba:Activo</c> o sin la clave Inbound la siembra es
    /// inerte y no toca el almacén, en cualquier entorno.
    /// </summary>
    [Theory]
    [InlineData("Production", false, true)]
    [InlineData("Production", true, false)]
    [InlineData("Development", false, true)]
    [InlineData("Development", true, false)]
    public async Task Sin_las_dos_claves_la_siembra_es_inerte_y_no_toca_el_almacen(string entorno, bool datosPrueba, bool inbound)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = datosPrueba.ToString(),
            [InboundDemoSeeder.ClaveConfiguracion] = inbound.ToString()
        }).Build();

        var almacen = new AlmacenDeSiembraInboundEnMemoria();
        var siembra = () => InboundDemoSeeder.SeedAsync(
            dbContext: null!, userManager: null!, userStore: null!, almacen, configuracion, new EntornoDePrueba(entorno), NullLogger.Instance);

        await siembra.Should().NotThrowAsync();
        almacen.Llamadas.Should().Be(0);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task La_linea_Inbound_con_el_rol_propietario_lanza_fuera_de_Development_antes_de_leer_nada(string entorno)
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = "true",
            [InboundDemoSeeder.ClaveConfiguracion] = "true"
        }).Build();

        var siembra = () => LineaInboundDemoSeeder.SeedAsync(dbContextBootstrap: null!, configuracion, new EntornoDePrueba(entorno), NullLogger.Instance);

        await siembra.Should().ThrowAsync<InvalidOperationException>().WithMessage("*solo puede activarse en Development*");
    }

    [Fact]
    public async Task La_linea_Inbound_es_inerte_sin_las_claves()
    {
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DatosPrueba:Activo"] = "true"
        }).Build();

        var siembra = () => LineaInboundDemoSeeder.SeedAsync(dbContextBootstrap: null!, configuracion, new EntornoDePrueba("Production"), NullLogger.Instance);

        await siembra.Should().NotThrowAsync();
    }
}
