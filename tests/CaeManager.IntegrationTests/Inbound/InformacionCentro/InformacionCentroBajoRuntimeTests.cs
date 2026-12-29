using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.EstadoMaterializado.Frescura;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.EstadoMaterializado;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using CaeManager.IntegrationTests.Tenants;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.InformacionCentro;

/// <summary>
/// B-29: Información del Centro con acuse bajo <c>cae_app_runtime</c> con el contexto firmado. El Tenant TCE es el Tenant
/// propietario de documentos, versiones y acuses; el Tenant TEC lee, descarga y acusa por las funciones <c>SECURITY DEFINER</c>
/// solo los documentos de un Centro donde tiene hoy la lectura efectiva de un contrato de acceso (Participación vigente). Otro
/// Tenant TEC no ve, no descarga ni acusa, y el Tenant TCE ve los acuses pero no puede escribirlos.
/// <para>
/// Desde la PR 2 las funciones tienen consumidor (<c>LectorInformacionCentroTecEnBase</c>) y la migración
/// <c>ConcedeInformacionCentroTec</c> da <c>EXECUTE</c> solo a <c>cae_app_runtime</c>. La descarga del PDF recorre la cadena
/// real: handler, lector, función definer, adaptador (opción (a) de Chris, «Puerta revisada (a)») y almacén de disco.
/// </para>
/// </summary>
public partial class InformacionCentroBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Tenant _operadorCae = new("Operador CAE externo de prueba");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly string _rutaArchivos = Path.Combine(Path.GetTempPath(), $"caemanager-informacion-centro-{Guid.NewGuid():N}");
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();

    private Guid _clienteId;
    private Guid _centroNorte;
    private Guid _documentoNorte;
    private Guid _versionNorte;
    private Guid _documentoSur;
    private Guid _versionSur;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tce, _tec, _otroTec, _operadorCae);

        var cliente = Empresa.CrearComoCliente("Cliente empresarial de Delta Sur", "B10380186", false, null, null);
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        var otroContratista = new Empresa("Otro contratista de prueba", "B10380202");
        contexto.Empresas.AddRange(cliente, contratista, otroContratista);
        var norte = new Centro(cliente.Id, cliente.Id, "Nave logística norte");
        var sur = new Centro(cliente.Id, cliente.Id, "Nave logística sur");
        contexto.Centros.AddRange(norte, sur);
        await contexto.SaveChangesAsync();
        (_clienteId, _centroNorte) = (cliente.Id, norte.Id);

        var contratoNorte = ContratoAcceso.Crear(cliente.Id, norte.Id, contratista.Id, _hoy.AddDays(-10), null, null);
        contratoNorte.VincularTenantContratista(_tec.Id);
        var contratoSur = ContratoAcceso.Crear(cliente.Id, sur.Id, otroContratista.Id, _hoy.AddDays(-10), null, null);
        contratoSur.VincularTenantContratista(_otroTec.Id);
        contexto.ContratosAcceso.AddRange(contratoNorte, contratoSur);
        contexto.ProductosContratados.Add(LineaInbound());

        var documentoNorte = DocumentoInformacionCentro.Publicar(norte.Id, "Normas de seguridad", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Firmado, Archivo('a'), _usuarioTce, DateTime.UtcNow, _hoy);
        var documentoSur = DocumentoInformacionCentro.Publicar(sur.Id, "Plan de emergencia", TipoInformacionCentro.MedidasEmergencia,
            ModalidadAcuseInformacion.Leido, Archivo('b'), _usuarioTce, DateTime.UtcNow, _hoy);
        contexto.DocumentosInformacionCentro.AddRange(documentoNorte, documentoSur);
        await contexto.SaveChangesAsync();
        (_documentoNorte, _versionNorte) = (documentoNorte.Id, documentoNorte.VersionVigente.Id);
        (_documentoSur, _versionSur) = (documentoSur.Id, documentoSur.VersionVigente.Id);
    }

    public async Task DisposeAsync()
    {
        if (Directory.Exists(_rutaArchivos)) Directory.Delete(_rutaArchivos, recursive: true);
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadena);
    }

    /// <summary>
    /// Con consumidor (PR 2), <c>EXECUTE</c> solo para <c>cae_app_runtime</c>: ni <c>PUBLIC</c>, ni Soporte TALVEG, ni el
    /// aprovisionamiento. Y el <c>Down</c> de la migración lo retira.
    /// </summary>
    [Fact]
    public async Task Solo_el_runtime_las_ejecuta_y_el_Down_lo_retira()
    {
        var firmas = new[]
        {
            "public.app_inbound_tec_informacion_centro()",
            "public.app_inbound_tec_archivo_informacion_centro(uuid)",
            "public.app_inbound_tec_acusar_informacion_centro(uuid,text,text)",
        };

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        foreach (var firma in firmas)
            (await PrivilegiosAsync(conexion, transaccion, firma)).Should().Be((true, false, false, false), firma);

        var migracion = new CaeManager.Migrations.PostgreSQL.Migrations.ConcedeInformacionCentroTec();
        await EjecutarAsync(conexion, transaccion,
            migracion.DownOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>().Single().Sql);
        foreach (var firma in firmas)
            (await PrivilegiosAsync(conexion, transaccion, firma)).Should().Be((false, false, false, false), $"{firma} tras el Down");
        await transaccion.RollbackAsync();
    }

    private static async Task<(bool Runtime, bool Soporte, bool Aprovisionamiento, bool Public)> PrivilegiosAsync(
        NpgsqlConnection conexion, NpgsqlTransaction transaccion, string firma)
    {
        await using var comando = new NpgsqlCommand(
            """
            SELECT has_function_privilege('cae_app_runtime', @f::regprocedure, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', @f::regprocedure, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', @f::regprocedure, 'EXECUTE'),
                   EXISTS (SELECT 1 FROM pg_proc p, aclexplode(COALESCE(p.proacl, acldefault('f', p.proowner))) a
                           WHERE p.oid = @f::regprocedure AND a.grantee = 0 AND a.privilege_type = 'EXECUTE');
            """, conexion, transaccion);
        comando.Parameters.AddWithValue("f", firma);
        await using var lector = await comando.ExecuteReaderAsync();
        await lector.ReadAsync();
        return (lector.GetBoolean(0), lector.GetBoolean(1), lector.GetBoolean(2), lector.GetBoolean(3));
    }

    /// <summary>
    /// La descarga de punta a punta (opción (a) de Chris): el Tenant TCE guarda el PDF cifrado en su carpeta y lo publica; el
    /// handler del Tenant TEC, con el lector real sobre la función definer y el adaptador real sobre el almacén de disco, lo
    /// devuelve descifrado con la clave del Tenant TCE y con la huella publicada.
    /// </summary>
    [Fact]
    public async Task El_Tenant_TEC_descarga_el_PDF_de_la_version_vigente_por_la_puerta_revisada()
    {
        var (version, contenido) = await PublicarPdfRealAsync();

        await using var descargado = await DescargarAsync(_tec.Id, _usuarioTec, version);

        descargado.Should().NotBeNull();
        using var memoria = new MemoryStream();
        await descargado!.Contenido.CopyToAsync(memoria);
        memoria.ToArray().Should().Equal(contenido, "es el PDF que publicó el Tenant TCE, descifrado con su clave");
        descargado.NombreArchivo.Should().Be("Normas de seguridad.pdf");
        descargado.TipoMime.Should().Be("application/pdf");
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_descarga_el_PDF()
    {
        var (version, _) = await PublicarPdfRealAsync();

        (await SeDescargaAsync(_otroTec.Id, _usuarioOtroTec, version)).Should().BeFalse(
            "el otro Tenant TEC no tiene contrato de acceso en el Centro norte");
        (await SeDescargaAsync(_tec.Id, _usuarioTec, version)).Should().BeTrue("el control: el Tenant TEC del contrato sí descarga");
    }

    /// <summary>
    /// La ruta del visor bajo runtime: el manejador real del endpoint y el handler real de la query, con RLS, función de la base y
    /// almacén reales. El Tenant TEC del contrato recibe el PDF en línea, incrustable solo en el mismo origen; otro Tenant TEC, con
    /// la misma versión, recibe lo mismo que con una versión que no existe: 404, sin un byte ni cabecera de descarga. Es la
    /// prueba entre Tenants que pide <c>EndpointsQueSirvenBinariosEstanCatalogadosTests</c> para esta ruta.
    /// </summary>
    [Fact]
    public async Task La_ruta_del_visor_sirve_el_PDF_al_Tenant_TEC_del_contrato_y_no_distingue_a_otro_Tenant_TEC_de_una_version_inexistente()
    {
        CaeManager.Web.Features.Inbound.TenantTec.InformacionCentroTecEndpoints.Plantilla
            .Should().Be("/inbound/informacion-centro-tec/versiones/{versionId:guid}/archivo");
        var (version, contenido) = await PublicarPdfRealAsync();

        var propia = await ServirLaRutaAsync(_tec.Id, _usuarioTec, version);
        propia.Estado.Should().Be(200, "control positivo: el Tenant TEC del contrato abre el PDF");
        propia.Cuerpo.Should().Equal(contenido);
        propia.Cabeceras["Content-Disposition"].Should().StartWith("inline");
        propia.Cabeceras["X-Content-Type-Options"].Should().Be("nosniff");
        propia.Cabeceras["X-Frame-Options"].Should().Be("SAMEORIGIN");

        var ajena = await ServirLaRutaAsync(_otroTec.Id, _usuarioOtroTec, version);
        var inexistente = await ServirLaRutaAsync(_otroTec.Id, _usuarioOtroTec, Guid.NewGuid());

        ajena.Estado.Should().Be(404, "el otro Tenant TEC no tiene contrato de acceso en el Centro norte");
        ajena.Cuerpo.Should().BeEmpty("no sale ningún byte del PDF");
        ajena.Cabeceras.Should().NotContainKey("Content-Disposition");
        ajena.Estado.Should().Be(inexistente.Estado, "una versión ajena no se distingue de una que no existe");
        ajena.Cabeceras.Should().Equal(inexistente.Cabeceras, "ni por las cabeceras");
    }

    private async Task<(int Estado, byte[] Cuerpo, Dictionary<string, string> Cabeceras)> ServirLaRutaAsync(
        Guid tenant, Guid usuario, Guid version)
    {
        // El endpoint tal como lo mapea la aplicación: su plantilla, el enlace del Guid de la ruta y el delegado de la petición, con el
        // handler real detrás y el Tenant de la sesión (la autenticación y la autorización de la ruta las pone el host de Program.cs).
        var mediador = new DespachoALaDescarga(consulta => DescargarAsync(tenant, usuario, consulta.VersionId));
        var colecion = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(colecion);
        Microsoft.Extensions.DependencyInjection.RoutingServiceCollectionExtensions.AddRouting(colecion);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<MediatR.ISender>(colecion, mediador);
        var servicios = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(colecion);

        var rutas = new RutasDelEndpoint(servicios);
        CaeManager.Web.Features.Inbound.TenantTec.InformacionCentroTecEndpoints.MapInformacionCentroTecEndpoints(rutas);
        var endpoint = rutas.DataSources.SelectMany(d => d.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().Single();
        endpoint.RoutePattern.RawText.Should().Be(CaeManager.Web.Features.Inbound.TenantTec.InformacionCentroTecEndpoints.Plantilla);
        endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()!.Roles.Should().Be("Administrador");

        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = servicios };
        http.Request.Method = "GET";
        http.Request.Path = CaeManager.Web.Features.Inbound.TenantTec.InformacionCentroTecEndpoints.Ruta(version);
        http.Request.RouteValues["versionId"] = version.ToString();
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);

        return (http.Response.StatusCode, ((MemoryStream)http.Response.Body).ToArray(),
            http.Response.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase));
    }

    private sealed class RutasDelEndpoint(IServiceProvider servicios) : Microsoft.AspNetCore.Routing.IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider => servicios;
        public ICollection<Microsoft.AspNetCore.Routing.EndpointDataSource> DataSources { get; } = [];
        public Microsoft.AspNetCore.Builder.IApplicationBuilder CreateApplicationBuilder() =>
            new Microsoft.AspNetCore.Builder.ApplicationBuilder(servicios);
    }

    /// <summary>Lleva la query del endpoint al handler real; cualquier otra petición es un error del test.</summary>
    private sealed class DespachoALaDescarga(
        Func<DescargarInformacionCentroTecQuery, Task<ArchivoInformacionCentroDescargado?>> despachar) : MediatR.ISender
    {
        public async Task<TResponse> Send<TResponse>(MediatR.IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not DescargarInformacionCentroTecQuery consulta)
                throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}.");
            return (TResponse)(object)(await despachar(consulta))!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : MediatR.IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(MediatR.IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Participación vencida: el contrato de acceso sigue vigente, pero la Participación del Tenant TEC se retiró hoy (el día de
    /// la retirada ya no cuenta) y otra Empresa contratista sigue en el contrato. Sin lectura efectiva hoy, no descarga, no lista
    /// y no acusa.
    /// </summary>
    [Fact]
    public async Task Con_la_Participacion_vencida_el_Tenant_TEC_no_descarga_ni_acusa()
    {
        var (version, _) = await PublicarPdfRealAsync();
        (await SeDescargaAsync(_tec.Id, _usuarioTec, version)).Should().BeTrue("antes de retirar la Participación descarga");

        await using (var contexto = Contexto(_tce.Id))
        {
            var relevo = new Empresa("Relevo del contratista norte", "B10380228");
            contexto.Empresas.Add(relevo);
            await contexto.SaveChangesAsync();
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.CentroId == _centroNorte);
            var delTec = contrato.Participaciones.Single(p => p.EmpresaContratistaId == contrato.EmpresaContratistaId);
            contrato.AnadirParticipacion(relevo.Id, _hoy.AddDays(-5));
            contrato.RetirarParticipacionPorId(delTec.Id, _hoy, _usuarioTce, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await SeDescargaAsync(_tec.Id, _usuarioTec, version)).Should().BeFalse();
        (await ListarAsync(_tec.Id, _usuarioTec)).Should().BeEmpty();
        (await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_tec.Id, _usuarioTec, version, "Ana", "Gerente")))
            .SqlState.Should().Be("P0002");
    }

    /// <summary>
    /// La guarda del adaptador, con el almacén real: aunque llegara un DTO con el Tenant TCE y una referencia de otra carpeta
    /// (la del Tenant TEC, donde sí hay un archivo), no se abre. La base ya lo impide con
    /// <c>CK_VersionesInformacionCentro_ArchivoDelTenant</c>; esta es la segunda barrera.
    /// </summary>
    [Fact]
    public async Task El_adaptador_rechaza_una_clave_fuera_de_la_carpeta_del_Tenant_TCE()
    {
        string claveDelTec;
        await using (var flujo = new MemoryStream(PdfMinimo()))
            claveDelTec = await Almacen(_tec.Id).GuardarAsync(flujo, "propio.pdf");
        claveDelTec.Should().StartWith($"{_tec.Id:N}/");

        IAlmacenInformacionCentroInbound puerta = Adaptador(_tec.Id);
        var abrir = () => puerta.AbrirAsync(new ArchivoInformacionCentroDto(_tce.Id, claveDelTec, "propio.pdf", new string('a', 64)));

        await abrir.Should().ThrowAsync<FileNotFoundException>();
        var conTenantVacio = () => puerta.AbrirAsync(new ArchivoInformacionCentroDto(Guid.Empty, claveDelTec, "propio.pdf", new string('a', 64)));
        await conTenantVacio.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task El_lector_de_Infrastructure_traduce_las_filas_y_los_errores_de_las_funciones()
    {
        var listado = await ConLectorAsync(_tec.Id, _usuarioTec, l => l.ListarAsync());
        listado.Should().ContainSingle().Which.Should().Match<InformacionCentroTecFilaDto>(f =>
            f.VersionId == _versionNorte && f.TenantPropietarioId == _tce.Id && f.Tipo == TipoInformacionCentro.InformacionRiesgos
            && f.Modalidad == ModalidadAcuseInformacion.Firmado && f.Numero == 1 && f.AcusadoEnUtc == null);

        var sinFirmante = await ConLectorAsync(_tec.Id, _usuarioTec, l => l.AcusarAsync(_versionNorte, "Ana", null));
        sinFirmante.EsFallido.Should().BeTrue();
        sinFirmante.Error.Should().Be(InformacionCentroErrores.FaltaFirmante);

        var ajena = await ConLectorAsync(_otroTec.Id, _usuarioOtroTec, l => l.AcusarAsync(_versionNorte, "Eva", "Jefa"));
        ajena.Error.Should().Be(InformacionCentroErrores.VersionNoEncontrada);

        var acuse = await ConLectorAsync(_tec.Id, _usuarioTec, l => l.AcusarAsync(_versionNorte, "Ana", "Gerente"));
        acuse.EsExitoso.Should().BeTrue();
        (await ConLectorAsync(_tec.Id, _usuarioTec, l => l.ListarAsync())).Single().FirmanteNombre.Should().Be("Ana");
        (await ConLectorAsync(_tec.Id, _usuarioTec, l => l.ArchivoAsync(Guid.NewGuid()))).Should().BeNull();
    }

    [Fact]
    public async Task Cada_Tenant_TEC_ve_solo_la_informacion_de_los_Centros_de_sus_contratos()
    {
        var delTec = await ListarAsync(_tec.Id, _usuarioTec);
        delTec.Should().ContainSingle().Which.Should().Match<FilaInformacion>(f =>
            f.DocumentoId == _documentoNorte && f.VersionId == _versionNorte && f.TenantPropietarioId == _tce.Id
            && f.CentroId == _centroNorte && f.Centro == "Nave logística norte" && f.Modalidad == "Firmado" && f.Numero == 1
            && f.PlazoAcuseHasta == _hoy.AddDays(7) && f.AcusadoEnUtc == null);

        (await ListarAsync(_otroTec.Id, _usuarioOtroTec)).Select(f => f.DocumentoId).Should().Equal([_documentoSur],
            "el otro Tenant TEC solo participa en el contrato del Centro sur");
        (await ListarAsync(_tce.Id, _usuarioTce)).Should().BeEmpty("el Tenant TCE no es Empresa contratista de sus propios Centros");
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(-1, false)]
    public async Task El_contrato_Finalizado_solo_da_lectura_y_acuse_al_Tenant_TEC_vinculado_hasta_el_cierre_real(
        int diasHastaElCierre, bool conservaLectura)
    {
        var (version, _) = await PublicarPdfRealAsync();
        (await SeDescargaAsync(_tec.Id, _usuarioTec, version)).Should().BeTrue("con el contrato Activo descarga ese PDF");

        await using (var contexto = Contexto(_tce.Id))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.CentroId == _centroNorte);
            contrato.Finalizar(_hoy.AddDays(diasHastaElCierre), _hoy);
            contrato.Estado.Should().Be(EstadoContratoAcceso.Finalizado);
            await contexto.SaveChangesAsync();
        }

        (await ListarAsync(_otroTec.Id, _usuarioOtroTec)).Select(f => f.VersionId).Should().Equal([_versionSur]);
        (await SeDescargaAsync(_otroTec.Id, _usuarioOtroTec, version)).Should().BeFalse();
        (await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_otroTec.Id, _usuarioOtroTec, version, "Eva", "Jefa")))
            .SqlState.Should().Be("P0002");

        (await SeDescargaAsync(_tec.Id, _usuarioTec, version)).Should().Be(conservaLectura);
        if (conservaLectura)
        {
            (await ListarAsync(_tec.Id, _usuarioTec)).Should().ContainSingle().Which.VersionId.Should().Be(version);
            await AcusarAsync(_tec.Id, _usuarioTec, version, "Ana", "Gerente");
            (await ListarAsync(_tec.Id, _usuarioTec)).Should().ContainSingle().Which.AcusadoEnUtc.Should().NotBeNull();
        }
        else
        {
            (await ListarAsync(_tec.Id, _usuarioTec)).Should().BeEmpty();
            (await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_tec.Id, _usuarioTec, version, "Ana", "Gerente")))
                .SqlState.Should().Be("P0002");
        }
    }

    [Fact]
    public async Task El_Tenant_TEC_acusa_con_nombre_y_cargo_y_el_acuse_es_del_Tenant_TCE()
    {
        var acuse = await AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "  Ana Pérez ", "Gerente");
        (await AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Otra persona", "Otro cargo")).Should().Be(acuse,
            "acusar dos veces la misma versión es idempotente y conserva el primer acuse");

        var fila = (await ListarAsync(_tec.Id, _usuarioTec)).Single();
        fila.AcusadoEnUtc.Should().NotBeNull();
        (fila.FirmanteNombre, fila.FirmanteCargo).Should().Be(("Ana Pérez", "Gerente"));

        await using var contexto = Contexto(_tce.Id);
        var guardado = await contexto.AcusesInformacionCentro.IgnoreQueryFilters().SingleAsync();
        guardado.Id.Should().Be(acuse);
        guardado.TenantId.Should().Be(_tce.Id, "la prueba de entrega es del Tenant TCE");
        guardado.TenantContratistaId.Should().Be(_tec.Id, "el Tenant TEC sale del contexto firmado");
        guardado.UsuarioId.Should().Be(_usuarioTec, "el usuario sale del contexto firmado");
        guardado.TenantOrigenId.Should().BeNull("acusa una persona del propio Tenant TEC, no de un Operador CAE externo");
        guardado.VersionId.Should().Be(_versionNorte);
        guardado.Modalidad.Should().Be(ModalidadAcuseInformacion.Firmado);
        guardado.HuellaSha256.Should().Be(new string('a', 64));

        (await ContarAcusesComoRuntimeAsync(_tce.Id, _usuarioTce)).Should().Be(1, "el Tenant TCE ve los acuses de su información");
        (await ContarAcusesComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().Be(0, "la fila no es del Tenant TEC: solo la ve por la función");
        (await ContarAcusesComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().Be(0);
    }

    /// <summary>
    /// Dos conexiones acusan a la vez la misma versión: la segunda llega con la primera sin confirmar y espera al índice único
    /// (<c>ON CONFLICT DO NOTHING</c>); al confirmar la primera, ambas devuelven el mismo identificador y queda una sola fila.
    /// </summary>
    [Fact]
    public async Task Dos_acuses_simultaneos_de_la_misma_version_dejan_una_sola_fila_y_el_mismo_identificador()
    {
        var primero = Guid.Empty;
        var segundo = Guid.Empty;
        Task? segundaConexion = null;

        await ComoRuntimeAsync(_tec.Id, _usuarioTec, async (conexion, transaccion) =>
        {
            await using var comando = new NpgsqlCommand(
                "SELECT public.app_inbound_tec_acusar_informacion_centro(@version, 'Ana Pérez', 'Gerente');", conexion, transaccion);
            comando.Parameters.AddWithValue("version", _versionNorte);
            primero = (Guid)(await comando.ExecuteScalarAsync())!;

            segundaConexion = Task.Run(async () => segundo = await AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Otra persona", "Otro cargo"));
            // Se observa la espera efectiva antes de confirmar: una tercera conexión ve a la segunda bloqueada en un Lock.
            await EsperarUnaConexionBloqueadaAsync();
            segundaConexion.IsCompleted.Should().BeFalse("la segunda conexión espera a que la primera confirme su acuse");
        });
        await segundaConexion!;

        primero.Should().NotBeEmpty();
        segundo.Should().Be(primero, "el acuse es idempotente también con dos conexiones a la vez");
        await using var contexto = Contexto(_tce.Id);
        var guardados = await contexto.AcusesInformacionCentro.IgnoreQueryFilters().ToListAsync();
        guardados.Should().ContainSingle().Which.Id.Should().Be(primero);
        guardados.Single().FirmanteNombre.Should().Be("Ana Pérez", "conserva el primer acuse");
    }

    /// <summary>Espera, con tope, a que alguna conexión de la base de pruebas esté bloqueada esperando un bloqueo (<c>wait_event_type = 'Lock'</c>).</summary>
    private async Task EsperarUnaConexionBloqueadaAsync()
    {
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        var limite = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < limite)
        {
            await using var comando = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND wait_event_type = 'Lock';",
                observadora);
            if ((long)(await comando.ExecuteScalarAsync())! > 0)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Ninguna conexión llegó a esperar un bloqueo en 20 s: la segunda no llegó al índice único.");
    }

    [Fact]
    public async Task El_acuse_de_un_Operador_CAE_externo_guarda_su_Tenant_de_origen()
    {
        var gestora = Guid.NewGuid();

        await ComoRuntimeAsync(_tec.Id, gestora, async (conexion, transaccion) =>
        {
            await using var comando = new NpgsqlCommand(
                "SELECT public.app_inbound_tec_acusar_informacion_centro(@version, 'Marta Gil', 'Gestora CAE');", conexion, transaccion);
            comando.Parameters.AddWithValue("version", _versionNorte);
            await comando.ExecuteScalarAsync();
        }, tenantOrigen: _operadorCae.Id);

        await using var contexto = Contexto(_tce.Id);
        var guardado = await contexto.AcusesInformacionCentro.IgnoreQueryFilters().SingleAsync();
        (guardado.TenantContratistaId, guardado.UsuarioId, guardado.TenantOrigenId).Should().Be((_tec.Id, gestora, (Guid?)_operadorCae.Id),
            "la prueba distingue el acuse de la Empresa contratista del de su Operador CAE externo");
    }

    [Fact]
    public async Task La_firma_exige_nombre_y_cargo_y_la_lectura_no_los_guarda()
    {
        var sinCargo = await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Ana", " "));
        sinCargo.SqlState.Should().Be("22023");

        await AcusarAsync(_otroTec.Id, _usuarioOtroTec, _versionSur, "Nombre ignorado", "Cargo ignorado");
        var leida = (await ListarAsync(_otroTec.Id, _usuarioOtroTec)).Single();
        leida.AcusadoEnUtc.Should().NotBeNull();
        (leida.FirmanteNombre, leida.FirmanteCargo).Should().Be(((string?)null, (string?)null), "en la modalidad Leído no firma nadie");
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_descarga_ni_acusa_y_recibe_el_mismo_error_que_una_version_inexistente()
    {
        (await ArchivoAsync(_otroTec.Id, _usuarioOtroTec, _versionNorte)).Should().BeNull();
        var ajena = await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_otroTec.Id, _usuarioOtroTec, _versionNorte, "Eva", "Jefa"));
        var inexistente = await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_otroTec.Id, _usuarioOtroTec, Guid.NewGuid(), "Eva", "Jefa"));
        (ajena.SqlState, ajena.MessageText).Should().Be((inexistente.SqlState, inexistente.MessageText), "no revela si la versión existe");
        ajena.SqlState.Should().Be("P0002");

        var propio = await ArchivoAsync(_tec.Id, _usuarioTec, _versionNorte);
        propio.Should().NotBeNull();
        propio!.Value.TenantPropietarioId.Should().Be(_tce.Id);
        propio.Value.ArchivoUrl.Should().StartWith($"{_tce.Id:N}/", "la referencia es de la carpeta del Tenant TCE");

        await using var contexto = Contexto(_tce.Id);
        (await contexto.AcusesInformacionCentro.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task El_Tenant_TCE_no_puede_fabricar_un_acuse()
    {
        var insertar = () => ComoRuntimeAsync(_tce.Id, _usuarioTce, (c, t) => EjecutarAsync(c, t, $"""
            INSERT INTO public."AcusesInformacionCentro" ("Id", "TenantId", "VersionId", "TenantContratistaId", "UsuarioId",
                "Modalidad", "FirmanteNombre", "FirmanteCargo", "HuellaSha256", "AcusadoEnUtc")
            VALUES ('{Guid.NewGuid()}', '{_tce.Id}', '{_versionNorte}', '{_tec.Id}', '{_usuarioTce}', 'Firmado', 'Falso', 'Falso',
                    '{new string('a', 64)}', now())
            """));

        (await Assert.ThrowsAsync<PostgresException>(insertar)).SqlState.Should().Be("42501");
    }

    /// <summary>
    /// Privilegios por columna del runtime del Tenant TCE: puede sustituir una versión y renovar el token del documento, que es
    /// lo que hace publicar una versión nueva, pero no puede cambiar el PDF, la huella ni el número de una versión ya publicada
    /// (que un Tenant TEC pudo acusar), ni borrar nada, ni cambiar los datos del documento.
    /// </summary>
    [Theory]
    [InlineData("UPDATE public.\"VersionesInformacionCentro\" SET \"Estado\" = 'Sustituida', \"SustituidaEnUtc\" = now()", true)]
    [InlineData("UPDATE public.\"DocumentosInformacionCentro\" SET \"Version\" = '0190a1b2-0000-7000-8000-000000000000'", true)]
    [InlineData("UPDATE public.\"VersionesInformacionCentro\" SET \"HuellaSha256\" = repeat('f', 64)", false)]
    [InlineData("UPDATE public.\"VersionesInformacionCentro\" SET \"ArchivoUrl\" = \"ArchivoUrl\"", false)]
    [InlineData("UPDATE public.\"VersionesInformacionCentro\" SET \"Numero\" = 9", false)]
    [InlineData("UPDATE public.\"DocumentosInformacionCentro\" SET \"Modalidad\" = 'Leido'", false)]
    [InlineData("DELETE FROM public.\"VersionesInformacionCentro\"", false)]
    [InlineData("DELETE FROM public.\"DocumentosInformacionCentro\"", false)]
    [InlineData("UPDATE public.\"AcusesInformacionCentro\" SET \"FirmanteNombre\" = 'Otro'", false)]
    [InlineData("DELETE FROM public.\"AcusesInformacionCentro\"", false)]
    public async Task El_runtime_del_Tenant_TCE_solo_cambia_las_columnas_de_publicar_una_version(string sql, bool permitido)
    {
        // Cada prueba tiene su propia base (CadenaConexionUnica), así que lo permitido puede confirmarse sin afectar a otra.
        var ejecutar = () => ComoRuntimeAsync(_tce.Id, _usuarioTce, (conexion, transaccion) =>
            EjecutarAsync(conexion, transaccion, sql + " WHERE \"TenantId\" = '" + _tce.Id + "'"));

        if (permitido)
            await ejecutar.Should().NotThrowAsync(sql);
        else
            (await Assert.ThrowsAsync<PostgresException>(ejecutar)).SqlState.Should().Be("42501", sql);
    }

    [Theory]
    [InlineData("{0}/../{1}/normas.pdf")]
    [InlineData("{0}/sub/normas.pdf")]
    [InlineData("{0}/")]
    [InlineData("{0}/..normas.pdf")]
    [InlineData("{1}/normas.pdf")]
    public async Task La_base_rechaza_una_referencia_fuera_de_la_carpeta_del_Tenant_TCE(string forma)
    {
        var referencia = string.Format(forma, _tce.Id.ToString("N"), _tec.Id.ToString("N"));

        var cambiar = () => EjecutarComoPropietarioAsync(
            $"UPDATE public.\"VersionesInformacionCentro\" SET \"ArchivoUrl\" = '{referencia}' WHERE \"Id\" = '{_versionNorte}'");

        (await Assert.ThrowsAsync<PostgresException>(cambiar)).ConstraintName.Should().Be("CK_VersionesInformacionCentro_ArchivoDelTenant");
    }

    private async Task EjecutarComoPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Una_version_nueva_reabre_el_acuse_y_la_sustituida_ya_no_se_acusa()
    {
        var primerAcuse = await AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Ana", "Gerente");
        var primera = (await ListarAsync(_tec.Id, _usuarioTec)).Single();
        primera.AcusadoEnUtc.Should().NotBeNull();

        Guid nueva;
        await using (var contexto = Contexto(_tce.Id))
        {
            var documento = await contexto.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
            nueva = documento.PublicarVersion(Archivo('c'), "Nuevo punto de reunión", _usuarioTce, DateTime.UtcNow, _hoy).Id;
            await contexto.SaveChangesAsync();
        }

        var fila = (await ListarAsync(_tec.Id, _usuarioTec)).Single();
        (fila.VersionId, fila.Numero, fila.AcusadoEnUtc).Should().Be((nueva, 2, (DateTime?)null),
            "el acuse es de una versión: la nueva vuelve a pedirlo");
        (await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Ana", "Gerente")))
            .SqlState.Should().Be("P0002", "la versión sustituida ya no se acusa");
        (await ArchivoAsync(_tec.Id, _usuarioTec, _versionNorte)).Should().BeNull("solo se descarga la versión vigente");

        var segundoAcuse = await AcusarAsync(_tec.Id, _usuarioTec, nueva, "Luis", "Director");
        segundoAcuse.Should().NotBe(primerAcuse);
        await using var lectura = Contexto(_tce.Id);
        var acuses = await lectura.AcusesInformacionCentro.Where(a => a.TenantContratistaId == _tec.Id).ToListAsync();
        var anterior = acuses.Single(a => a.Id == primerAcuse);
        anterior.VersionId.Should().Be(_versionNorte);
        anterior.HuellaSha256.Should().Be(primera.HuellaSha256);
        primera.AcusadoEnUtc.Should().Be(anterior.AcusadoEnUtc);
        (anterior.FirmanteNombre, anterior.FirmanteCargo).Should().Be(("Ana", "Gerente"));
        var actual = acuses.Single(a => a.Id == segundoAcuse);
        actual.VersionId.Should().Be(nueva);
        actual.HuellaSha256.Should().Be(fila.HuellaSha256);
        (actual.FirmanteNombre, actual.FirmanteCargo).Should().Be(("Luis", "Director"));
    }

    /// <summary>
    /// Dos Tenants TEC autorizados sobre el mismo Centro y la misma versión: cada uno ve solo su propio acuse. Si el listado
    /// perdiera el filtro del Tenant TEC en el <c>LEFT JOIN</c> de los acuses, el segundo vería el firmante del primero (o la
    /// versión saldría duplicada).
    /// </summary>
    [Fact]
    public async Task Dos_Tenants_TEC_de_la_misma_version_ven_cada_uno_solo_su_acuse()
    {
        var segundoTec = new Tenant("Segundo Tenant TEC del Centro norte");
        var usuarioSegundoTec = Guid.NewGuid();
        await using (var contexto = Contexto(_tce.Id))
        {
            contexto.Tenants.Add(segundoTec);
            var segundoContratista = new Empresa("Segundo contratista del norte", "B10380210");
            contexto.Empresas.Add(segundoContratista);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(_clienteId, _centroNorte, segundoContratista.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(segundoTec.Id);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
        }

        await AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Ana Pérez", "Gerente");

        var delSegundo = (await ListarAsync(segundoTec.Id, usuarioSegundoTec)).Should().ContainSingle().Subject;
        delSegundo.VersionId.Should().Be(_versionNorte, "los dos Tenants TEC están autorizados sobre la misma versión");
        (delSegundo.AcusadoEnUtc, delSegundo.FirmanteNombre, delSegundo.FirmanteCargo).Should().Be(
            ((DateTime?)null, (string?)null, (string?)null), "el acuse del otro Tenant TEC no es suyo");

        await AcusarAsync(segundoTec.Id, usuarioSegundoTec, _versionNorte, "Luis Sanz", "Encargado");
        (await ListarAsync(segundoTec.Id, usuarioSegundoTec)).Single().FirmanteNombre.Should().Be("Luis Sanz");
        (await ListarAsync(_tec.Id, _usuarioTec)).Single().FirmanteNombre.Should().Be("Ana Pérez");
        (await ContarAcusesComoRuntimeAsync(_tce.Id, _usuarioTce)).Should().Be(2, "dos acuses de la misma versión, uno por Tenant TEC");
    }

    /// <summary>
    /// Decisión restrictiva de la coordinadora (revisión Codex de la #430), revisable por Chris: un Centro dado de baja cierra
    /// el listado, la descarga y el acuse aunque el contrato de acceso y la Participación sigan vigentes.
    /// </summary>
    [Fact]
    public async Task Un_Centro_dado_de_baja_cierra_las_tres_vias_del_Tenant_TEC()
    {
        (await ListarAsync(_tec.Id, _usuarioTec)).Should().ContainSingle("antes de la baja el Tenant TEC lee el Centro");

        await using (var contexto = Contexto(_tce.Id))
        {
            var centro = await contexto.Centros.IgnoreQueryFilters().SingleAsync(c => c.Id == _centroNorte);
            centro.MarcarComoEliminado(_usuarioTce);
            await contexto.SaveChangesAsync();
        }

        (await ListarAsync(_tec.Id, _usuarioTec)).Should().BeEmpty();
        (await ArchivoAsync(_tec.Id, _usuarioTec, _versionNorte)).Should().BeNull();
        (await Assert.ThrowsAsync<PostgresException>(() => AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Ana", "Gerente")))
            .SqlState.Should().Be("P0002");
    }

    [Theory]
    [InlineData("UPDATE public.\"VersionesInformacionCentro\" SET \"Estado\" = 'Publicada', \"SustituidaEnUtc\" = NULL WHERE \"Id\" = '{0}'")]
    [InlineData("UPDATE public.\"VersionesInformacionCentro\" SET \"SustituidaEnUtc\" = now() - interval '1 day' WHERE \"Id\" = '{0}'")]
    public async Task El_runtime_del_Tenant_TCE_no_reactiva_ni_cambia_una_version_sustituida(string forma)
    {
        Guid nueva;
        await using (var contexto = Contexto(_tce.Id))
        {
            var documento = await contexto.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
            nueva = documento.PublicarVersion(Archivo('c'), "Nuevo punto de reunión", _usuarioTce, DateTime.UtcNow, _hoy).Id;
            await contexto.SaveChangesAsync();
        }

        // Primero se sustituye la vigente, para que el índice de una sola publicada no sea quien lo impida.
        var reactivar = () => ComoRuntimeAsync(_tce.Id, _usuarioTce, (conexion, transaccion) => EjecutarAsync(conexion, transaccion,
            $"UPDATE public.\"VersionesInformacionCentro\" SET \"Estado\" = 'Sustituida', \"SustituidaEnUtc\" = now() WHERE \"Id\" = '{nueva}';"
            + string.Format(forma, _versionNorte)));

        var error = await Assert.ThrowsAsync<PostgresException>(reactivar);
        (error.SqlState, error.ConstraintName).Should().Be(("23514", "TR_VersionesInformacionCentro_SustitucionIrreversible"));
        // El rechazo real lleva lo que el contexto exige para leer su versión: la restricción y el texto propio del RAISE.
        CaeManagerDbContext.VersionDelRechazoDeSustitucion(new DbUpdateException("Fallo al guardar", error))
            .Should().Be(_versionNorte, error.MessageText);
    }

    /// <summary>
    /// Revisión Codex de la #543 (P2): el disparador rechaza con el mismo código, restricción y texto reactivar una versión
    /// sustituida o cambiar su fecha. Por el contexto, esas dos infracciones no son la carrera de dos publicaciones (el lote leyó
    /// la versión ya sustituida) y salen como el error de la base, no como conflicto de concurrencia.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reactivar_o_cambiar_la_fecha_de_una_version_sustituida_por_el_contexto_no_es_un_conflicto(bool reactivar)
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            var documento = await contexto.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
            documento.PublicarVersion(Archivo('c'), "Nuevo punto de reunión", _usuarioTce, DateTime.UtcNow, _hoy);
            await contexto.SaveChangesAsync();
        }

        await using var circuito = Contexto(_tce.Id);
        var sustituida = await circuito.VersionesInformacionCentro.SingleAsync(v => v.Id == _versionNorte);
        var entrada = circuito.Entry(sustituida);
        if (reactivar)
        {
            entrada.Property(v => v.Estado).CurrentValue = EstadoVersionInformacionCentro.Publicada;
            entrada.Property(v => v.SustituidaEnUtc).CurrentValue = null;
        }
        else
            entrada.Property(v => v.SustituidaEnUtc).CurrentValue = DateTime.UtcNow.AddDays(-1);

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => circuito.SaveChangesAsync());

        error.InnerException.Should().BeOfType<PostgresException>()
            .Which.ConstraintName.Should().Be(CaeManagerDbContext.DisparadorSustitucionIrreversibleInformacionCentro);
    }

    /// <summary>
    /// Revisión Codex de la #543 (P1, E10 de la auditoría de escritores): el circuito publicó una versión, que sigue rastreada,
    /// y otra publicación la sustituyó después. El repositorio relee el agregado: la vigente es la de la otra publicación, no
    /// dos publicadas, y el token es el de la base.
    /// </summary>
    [Fact]
    public async Task El_repositorio_relee_el_agregado_que_el_circuito_ya_tenia_rastreado()
    {
        await using var circuito = Contexto(_tce.Id);
        var repositorio = new DocumentoInformacionCentroRepository(circuito);
        var propia = await repositorio.ObtenerConVersionesAsync(_documentoNorte);
        var suya = propia!.PublicarVersion(Archivo('a'), "Del circuito", _usuarioTce, DateTime.UtcNow, _hoy).Id;
        await circuito.SaveChangesAsync();

        Guid ganadora;
        await using (var otra = Contexto(_tce.Id))
        {
            var documento = await otra.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
            ganadora = documento.PublicarVersion(Archivo('b'), "De otra persona", _usuarioTce, DateTime.UtcNow, _hoy).Id;
            await otra.SaveChangesAsync();
        }

        var releido = await repositorio.ObtenerConVersionesAsync(_documentoNorte);

        releido.Should().BeSameAs(propia, "es la instancia que el circuito ya rastreaba");
        releido!.VersionVigente.Id.Should().Be(ganadora);
        releido.Versiones.Single(v => v.Id == suya).Estado.Should().Be(EstadoVersionInformacionCentro.Sustituida);
        await using var comprobacion = Contexto(_tce.Id);
        releido.Version.Should().Be((await comprobacion.DocumentosInformacionCentro.SingleAsync(d => d.Id == _documentoNorte)).Version);
    }

    /// <summary>
    /// La referencia al PDF sobrevive a la sustitución. La compensación comprueba si la versión se guardó,
    /// aunque otra publicación se haya adelantado a esa comprobación.
    /// </summary>
    [Fact]
    public async Task La_compensacion_conserva_el_PDF_de_una_version_confirmada_que_otra_publicacion_ya_sustituyo()
    {
        Guid guardada;
        var archivo = Archivo('d');
        await using (var contexto = Contexto(_tce.Id))
        {
            var documento = await contexto.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
            guardada = documento.PublicarVersion(archivo, "Confirmada", _usuarioTce, DateTime.UtcNow, _hoy).Id;
            await contexto.SaveChangesAsync();
            documento.PublicarVersion(Archivo('e'), "Siguiente", _usuarioTce, DateTime.UtcNow, _hoy);
            await contexto.SaveChangesAsync();
        }

        await using var reintento = ContextoComoRuntime(_tce.Id, firmado: true);
        var repositorio = new DocumentoInformacionCentroRepository(reintento);
        var almacen = new AlmacenQueAnotaBorrados();
        var historica = await reintento.VersionesInformacionCentro.AsNoTracking().SingleAsync(v => v.Id == guardada);
        historica.Estado.Should().Be(EstadoVersionInformacionCentro.Sustituida);
        historica.ArchivoUrl.Should().Be(archivo.ArchivoUrl);

        await Assert.ThrowsAsync<DbUpdateException>(() => ArchivosInformacionCentro.GuardarOBorrarAsync(
            new GuardadoQueFalla(), repositorio, guardada, _centroNorte, almacen, archivo, NullLogger.Instance, CancellationToken.None));
        almacen.Borrados.Should().BeEmpty("la versión guardada referencia el PDF");

        (await repositorio.VersionGuardadaAsync(guardada, _centroNorte)).Should().BeTrue();

        var sinAlta = Archivo('f');
        await Assert.ThrowsAsync<DbUpdateException>(() => ArchivosInformacionCentro.GuardarOBorrarAsync(
            new GuardadoQueFalla(), repositorio, Guid.NewGuid(), _centroNorte, almacen, sinAlta, NullLogger.Instance, CancellationToken.None));
        almacen.Borrados.Should().Equal([sinAlta.ArchivoUrl], "solo se borra el PDF sin versión guardada");
    }

    [Fact]
    public async Task Tras_perder_la_respuesta_del_commit_el_reintento_recupera_la_identidad_del_circuito_y_se_conserva_el_PDF()
    {
        await using var servicios = ServiciosDelCircuito();
        await using var ambito = servicios.CreateAsyncScope();
        var sp = ambito.ServiceProvider;
        var fallo = new PerdidaDeRespuestaDelCommit();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>();
        // Sin pool, la reapertura no puede heredar la sesión física del primer intento.
        var cadena = new NpgsqlConnectionStringBuilder(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena)) { Pooling = false };
        ConfiguracionDeContexto.Aplicar(opciones, sp, cadena.ConnectionString);
        opciones.AddInterceptors(fallo);
        await using var circuito = new CaeManagerDbContext(opciones.Options, _proteccion, sp.GetRequiredService<ITenantActual>());
        var repositorio = new DocumentoInformacionCentroRepository(circuito);
        var almacen = new AlmacenQueAnotaBorrados();
        var registro = new LoggerQueCaptura();
        var archivo = Archivo('d');
        (Guid?, Guid?, Guid?, bool) identidadEsperada = (_tce.Id, _tce.Id, _usuarioTce, true);

        var guardada = await sp.GetRequiredService<PuertaAccesoDatos>().EjecutarAsync(async () =>
        {
            var documento = await repositorio.ObtenerConVersionesAsync(_documentoNorte);
            var nueva = documento!.PublicarVersion(archivo, "Confirmada", _usuarioTce, DateTime.UtcNow, _hoy);
            // El reintento puede chocar con el token, con el disparador o con una clave ya insertada.
            var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() => ArchivosInformacionCentro.GuardarOBorrarAsync(
                circuito, repositorio, nueva.Id, _centroNorte, almacen, archivo, registro, CancellationToken.None));
            if (error is not DbUpdateConcurrencyException)
                error.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);

            // La puerta todavía retiene la conexión que acaba de usar la compensación.
            var conexion = (NpgsqlConnection)circuito.Database.GetDbConnection();
            (await ContextoRlsFirmadoTests.ContextoValidadoAsync(conexion)).Should().Be(identidadEsperada);
            return nueva.Id;
        });

        fallo.Confirmaciones.Should().Be(1);
        fallo.Intentos.Should().HaveCount(2, "Npgsql debe repetir el guardado tras el fallo transitorio");
        fallo.Intentos.Select(i => i.Proceso).Should().OnlyHaveUniqueItems();
        foreach (var intento in fallo.Intentos)
            intento.Identidad.Should().Be(identidadEsperada);

        registro.Entradas.Should().Contain(e => e.Mensaje.Contains("la versión está guardada"),
            "si la compensación no viera el Centro también conservaría el PDF");
        almacen.Borrados.Should().BeEmpty();
        await using var comprobacion = Contexto(_tce.Id);
        (await comprobacion.VersionesInformacionCentro.SingleAsync(v => v.Id == guardada)).ArchivoUrl.Should().Be(archivo.ArchivoUrl);
    }

    private ServiceProvider ServiciosDelCircuito()
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _tce.Id });
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(_usuarioTce, tenantOrigenId: _tce.Id));
        servicios.AddSingleton<IClienteActivoSeleccionado>(new ConexionPorOperacionTests.SeleccionMutable());
        servicios.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioTce)));
        servicios.AddSingleton(BaseDatosPostgresDePruebas.FirmanteContextoRls);
        servicios.AddScoped<PuertaAccesoDatos>();
        servicios.AddScoped<AuditoriaInterceptor>();
        servicios.AddScoped<TenantRlsConnectionInterceptor>();
        servicios.AddScoped<TenantSelladoInterceptor>();
        servicios.AddSingleton<ConcurrenciaOptimistaInterceptor>();
        servicios.AddScoped<TomaDeArchivoApuntadoInterceptor>();
        servicios.AddSingleton<INotificadorEstadoTenant, NotificadorEstadoTenant>();
        servicios.AddScoped<AvisoEstadoTrasConfirmarInterceptor>();
        servicios.AddScoped<DetectorCambiosEstadoInterceptor>();
        return servicios.BuildServiceProvider();
    }

    private sealed class PerdidaDeRespuestaDelCommit : DbTransactionInterceptor
    {
        public List<(int Proceso, (Guid?, Guid?, Guid?, bool) Identidad)> Intentos { get; } = [];
        public int Confirmaciones { get; private set; }

        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            var conexion = (NpgsqlConnection)connection;
            Intentos.Add((conexion.ProcessID, await ContextoRlsFirmadoTests.ContextoValidadoAsync(conexion)));
            return result;
        }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (++Confirmaciones != 1) return;
            // shortcut: EF ya recibió la respuesta al COMMIT real, simular su pérdida en la red cuando el arnés tenga un proxy de PostgreSQL
            await eventData.Context!.Database.GetDbConnection().CloseAsync();
            throw new NpgsqlException("Respuesta del COMMIT perdida", new IOException("Corte simulado"));
        }
    }

    /// <summary>
    /// Revisión puente de la ronda 1 (MEDIA): bajo RLS, una conexión sin contexto firmado no ve ninguna fila. La comprobación
    /// no confunde «no la veo» con «no está»: sin ver el Centro responde null y la compensación conserva el PDF.
    /// </summary>
    [Fact]
    public async Task Sin_contexto_firmado_la_comprobacion_no_sabe_y_el_PDF_se_conserva()
    {
        await using var sinFirma = ContextoComoRuntime(_tce.Id, firmado: false);
        var repositorio = new DocumentoInformacionCentroRepository(sinFirma);
        var almacen = new AlmacenQueAnotaBorrados();

        (await repositorio.VersionGuardadaAsync(_versionNorte, _centroNorte)).Should().BeNull();
        (await repositorio.VersionGuardadaAsync(Guid.NewGuid(), _centroNorte)).Should().BeNull();
        await Assert.ThrowsAsync<DbUpdateException>(() => ArchivosInformacionCentro.GuardarOBorrarAsync(
            new GuardadoQueFalla(), repositorio, Guid.NewGuid(), _centroNorte, almacen, Archivo('e'), NullLogger.Instance, CancellationToken.None));
        almacen.Borrados.Should().BeEmpty();
    }

    /// <summary>
    /// La carrera de punta a punta en el runtime con contexto firmado: el circuito lee el documento, otra publicación gana, y
    /// el guardado real de la perdedora sale del contexto como conflicto de concurrencia. La compensación pregunta en ese
    /// mismo contexto, después del guardado fallido: su versión no está y su PDF se borra; la de la ganadora sí se ve.
    /// </summary>
    [Fact]
    public async Task Tras_el_guardado_fallido_real_la_compensacion_pregunta_en_el_mismo_contexto_del_runtime()
    {
        await using var circuito = ContextoComoRuntime(_tce.Id, firmado: true);
        var repositorio = new DocumentoInformacionCentroRepository(circuito);
        var leido = await repositorio.ObtenerConVersionesAsync(_documentoNorte);

        Guid ganadora;
        await using (var otra = Contexto(_tce.Id))
        {
            var documento = await otra.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
            ganadora = documento.PublicarVersion(Archivo('a'), "Gana", _usuarioTce, DateTime.UtcNow, _hoy).Id;
            await otra.SaveChangesAsync();
        }

        var archivo = Archivo('b');
        var perdedora = leido!.PublicarVersion(archivo, "Pierde", _usuarioTce, DateTime.UtcNow, _hoy).Id;
        var almacen = new AlmacenQueAnotaBorrados();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ArchivosInformacionCentro.GuardarOBorrarAsync(
            circuito, repositorio, perdedora, _centroNorte, almacen, archivo, NullLogger.Instance, CancellationToken.None));

        almacen.Borrados.Should().Equal([archivo.ArchivoUrl]);
        (await repositorio.VersionGuardadaAsync(ganadora, _centroNorte)).Should().BeTrue();
        (await repositorio.VersionGuardadaAsync(perdedora, _centroNorte)).Should().BeFalse();
    }

    /// <summary>
    /// Como el runtime de la aplicación: <c>cae_app_runtime</c>, con el contexto firmado del Tenant fijado en cada apertura de
    /// conexión, o sin él.
    /// </summary>
    private CaeManagerDbContext ContextoComoRuntime(Guid tenantId, bool firmado)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena), n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (firmado)
            opciones.AddInterceptors(new ContextoFirmadoEnLaSesion(tenantId, _usuarioTce));
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class ContextoFirmadoEnLaSesion(Guid tenant, Guid usuario) : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(System.Data.Common.DbConnection connection,
            Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEndEventData eventData, CancellationToken cancellationToken = default) =>
            await ContextoRlsDePruebas.FijarAsync((NpgsqlConnection)connection, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario);
    }

    private sealed class GuardadoQueFalla : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<int>(new DbUpdateException("el reintento choca con lo que el COMMIT perdido ya guardó"));
    }

    private sealed class AlmacenQueAnotaBorrados : IFileStorageService
    {
        public List<string> Borrados { get; } = [];

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Borrados.Add(identificador);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// La perdedora de dos publicaciones que leyeron el mismo token, sin barrera: en su lote, el UPDATE del documento con el
    /// token viejo no afecta a ninguna fila y el disparador rechaza el UPDATE de la versión ya sustituida antes de que EF lo
    /// compruebe. El contexto lo traduce al conflicto de concurrencia (no al nativo del token, que nunca llega a salir) y
    /// descarta el lote fallido; la ganadora queda como única versión nueva.
    /// </summary>
    [Fact]
    public async Task Publicar_una_version_sobre_otra_ya_publicada_con_el_mismo_token_es_un_conflicto_de_concurrencia()
    {
        await using var perdedora = Contexto(_tce.Id);
        var leido = await perdedora.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);

        Guid ganadora;
        await using (var otra = Contexto(_tce.Id))
        {
            var documento = await otra.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
            ganadora = documento.PublicarVersion(Archivo('a'), "Gana", _usuarioTce, DateTime.UtcNow, _hoy).Id;
            await otra.SaveChangesAsync();
        }

        leido.PublicarVersion(Archivo('b'), "Pierde", _usuarioTce, DateTime.UtcNow, _hoy);
        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => perdedora.SaveChangesAsync());

        error.InnerException.Should().BeOfType<DbUpdateException>()
            .Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.ConstraintName.Should().Be(CaeManagerDbContext.DisparadorSustitucionIrreversibleInformacionCentro);
        perdedora.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Should().BeEmpty("el lote rechazado no se reintenta en un guardado posterior del mismo contexto");

        await using var comprobacion = Contexto(_tce.Id);
        var guardado = await comprobacion.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
        guardado.Versiones.Should().HaveCount(2);
        guardado.VersionVigente.Id.Should().Be(ganadora);
        guardado.VersionVigente.Cambio.Should().Be("Gana");
    }

    [Fact]
    public async Task Con_EXECUTE_y_sin_contexto_firmado_fallan_cerradas()
    {
        foreach (var consulta in new[]
                 {
                     "SELECT * FROM public.app_inbound_tec_informacion_centro()",
                     $"SELECT * FROM public.app_inbound_tec_archivo_informacion_centro('{_versionNorte}')",
                     $"SELECT public.app_inbound_tec_acusar_informacion_centro('{_versionNorte}', 'Ana', 'Gerente')",
                 })
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var comando = new NpgsqlCommand(consulta, conexion);

            var error = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());
            (error.SqlState, error.MessageText).Should().Be(
                ("42501", "Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant."), consulta);
        }
    }

    private VersionInformacionCentro.ArchivoPublicado Archivo(char huella) =>
        new($"{_tce.Id:N}/{Guid.NewGuid():N}.pdf", "Normas de seguridad.pdf", new string(huella, 64));

    // Ruta absoluta: el entorno de host no se usa. Una por prueba, borrada en DisposeAsync.
    private DiskFileStorageService Almacen(Guid tenantId) =>
        new(Options.Create(new DiskFileStorageServiceOptions { Ruta = _rutaArchivos }), null!,
            new TenantActualAmbiental { TenantId = tenantId }, _proteccion, new CaeManager.Application.Common.AlertaOperativaInerte(),
            NullLogger<DiskFileStorageService>.Instance,
            new CaeManager.Application.Common.PresupuestoMemoriaDocumentos(
                Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));

    /// <summary>El adaptador real, sobre el almacén del Tenant activo (el Tenant TEC que pide), como en la aplicación.</summary>
    private AdaptadorAlmacenOriginalesInbound Adaptador(Guid tenantActivo) =>
        new(new LecturaDeDiscoDelTenantPropietario(Almacen(tenantActivo)));

    private static byte[] PdfMinimo() => "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n"u8.ToArray();

    /// <summary>
    /// Guarda un PDF cifrado en la carpeta del Tenant TCE y publica con él una versión nueva del documento del Centro norte, con
    /// la huella del contenido: la versión que el Tenant TEC descargará.
    /// </summary>
    private async Task<(Guid Version, byte[] Contenido)> PublicarPdfRealAsync()
    {
        var contenido = PdfMinimo();
        string clave;
        await using (var flujo = new MemoryStream(contenido))
            clave = await Almacen(_tce.Id).GuardarAsync(flujo, "normas.pdf");
        var huella = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contenido)).ToLowerInvariant();

        await using var contexto = Contexto(_tce.Id);
        var documento = await contexto.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync(d => d.Id == _documentoNorte);
        var version = documento.PublicarVersion(new VersionInformacionCentro.ArchivoPublicado(clave, "Normas de seguridad.pdf", huella),
            "PDF real", _usuarioTce, DateTime.UtcNow, _hoy);
        await contexto.SaveChangesAsync();
        return (version.Id, contenido);
    }

    /// <summary>El lector de Infrastructure con un DbContext bajo el runtime y el contexto firmado del Tenant TEC.</summary>
    private async Task<T> ConLectorAsync<T>(Guid tenant, Guid usuario, Func<LectorInformacionCentroTecEnBase, Task<T>> accion)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);
        var tenantActual = new TenantActualAmbiental { TenantId = tenant };
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options, new EphemeralDataProtectionProvider(), tenantActual);
        await contexto.Database.UseTransactionAsync(transaccion);

        var resultado = await accion(new LectorInformacionCentroTecEnBase(contexto));
        try
        {
            await transaccion.CommitAsync();
        }
        catch
        {
            // Como PuertaAccesoDatos: un resultado que es un recurso (el flujo de la descarga) y no llega a quien lo pidió
            // se cierra aquí.
            if (resultado is IAsyncDisposable recurso)
                await recurso.DisposeAsync();
            throw;
        }
        return resultado;
    }

    /// <summary>Si la descarga sirve el PDF; cierra el flujo, que lleva la reserva de memoria del almacén.</summary>
    private async Task<bool> SeDescargaAsync(Guid tenant, Guid usuario, Guid version)
    {
        await using var descargado = await DescargarAsync(tenant, usuario, version);
        return descargado is not null;
    }

    /// <summary>
    /// <see cref="DescargarInformacionCentroTecQueryHandler"/> con el lector y el adaptador reales; la capacidad y el rol se
    /// conceden con dobles (su matriz se prueba en Application.Tests): aquí se prueba la base y el almacén. Quien recibe el
    /// resultado lo cierra.
    /// </summary>
    private Task<ArchivoInformacionCentroDescargado?> DescargarAsync(Guid tenant, Guid usuario, Guid version) =>
        ConLectorAsync(tenant, usuario, lector => new DescargarInformacionCentroTecQueryHandler(
                new AutorizacionInboundQuePermite(),
                new CurrentUserServiceFalso(usuario, "Administrador", tenant),
                lector,
                Adaptador(tenant),
                NullLogger<DescargarInformacionCentroTecQueryHandler>.Instance)
            .Handle(new DescargarInformacionCentroTecQuery(version), CancellationToken.None));

    private sealed record FilaInformacion(
        Guid DocumentoId, Guid VersionId, Guid TenantPropietarioId, Guid CentroId, string Centro, string Nombre, string Tipo,
        string Modalidad, int Numero, DateTime PublicadaEnUtc, DateOnly PlazoAcuseHasta, string HuellaSha256, DateTime? AcusadoEnUtc,
        string? FirmanteNombre, string? FirmanteCargo);

    private async Task<List<FilaInformacion>> ListarAsync(Guid tenant, Guid usuario)
    {
        var filas = new List<FilaInformacion>();
        await ComoRuntimeAsync(tenant, usuario, async (conexion, transaccion) =>
        {
            await using var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_tec_informacion_centro();", conexion, transaccion);
            await using var lector = await comando.ExecuteReaderAsync();
            while (await lector.ReadAsync())
            {
                filas.Add(new FilaInformacion(
                    lector.GetGuid(0), lector.GetGuid(1), lector.GetGuid(2), lector.GetGuid(3), lector.GetString(4), lector.GetString(5),
                    lector.GetString(6), lector.GetString(7), lector.GetInt32(8), lector.GetFieldValue<DateTime>(9),
                    lector.GetFieldValue<DateOnly>(10), lector.GetString(11),
                    lector.IsDBNull(12) ? null : lector.GetFieldValue<DateTime>(12),
                    lector.IsDBNull(13) ? null : lector.GetString(13), lector.IsDBNull(14) ? null : lector.GetString(14)));
            }
        });
        return filas;
    }

    private async Task<(Guid TenantPropietarioId, string ArchivoUrl)?> ArchivoAsync(Guid tenant, Guid usuario, Guid version)
    {
        (Guid, string)? resultado = null;
        await ComoRuntimeAsync(tenant, usuario, async (conexion, transaccion) =>
        {
            await using var comando = new NpgsqlCommand(
                "SELECT \"TenantPropietarioId\", \"ArchivoUrl\" FROM public.app_inbound_tec_archivo_informacion_centro(@version);",
                conexion, transaccion);
            comando.Parameters.AddWithValue("version", version);
            await using var lector = await comando.ExecuteReaderAsync();
            if (await lector.ReadAsync())
                resultado = (lector.GetGuid(0), lector.GetString(1));
            (await lector.ReadAsync()).Should().BeFalse("una versión da como mucho un archivo");
        });
        return resultado;
    }

    private async Task<Guid> AcusarAsync(Guid tenant, Guid usuario, Guid version, string? nombre, string? cargo)
    {
        var id = Guid.Empty;
        await ComoRuntimeAsync(tenant, usuario, async (conexion, transaccion) =>
        {
            await using var comando = new NpgsqlCommand(
                "SELECT public.app_inbound_tec_acusar_informacion_centro(@version, @nombre, @cargo);", conexion, transaccion);
            comando.Parameters.AddWithValue("version", version);
            comando.Parameters.AddWithValue("nombre", (object?)nombre ?? DBNull.Value);
            comando.Parameters.AddWithValue("cargo", (object?)cargo ?? DBNull.Value);
            id = (Guid)(await comando.ExecuteScalarAsync())!;
        });
        return id;
    }

    private async Task<long> ContarAcusesComoRuntimeAsync(Guid tenant, Guid usuario)
    {
        long cuenta = 0;
        await ComoRuntimeAsync(tenant, usuario, async (conexion, transaccion) =>
        {
            await using var comando = new NpgsqlCommand("SELECT count(*) FROM public.\"AcusesInformacionCentro\";", conexion, transaccion);
            cuenta = (long)(await comando.ExecuteScalarAsync())!;
        });
        return cuenta;
    }

    private async Task ComoRuntimeAsync(Guid tenant, Guid usuario, Func<NpgsqlConnection, NpgsqlTransaction, Task> accion,
        Guid? tenantOrigen = null)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenantOrigen ?? tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);
        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");

        await accion(conexion, transaccion);
        await transaccion.CommitAsync();
    }

    private static async Task EjecutarAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
        await comando.ExecuteNonQueryAsync();
    }

    private static ProductoContratado LineaInbound() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        "cus_PagadorDeltaSur", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
