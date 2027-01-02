using System.Data.Common;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using Microsoft.Extensions.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Operaciones;
using CaeManager.IntegrationTests.Inbound.Requisitos;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Copias de evidencia validada de Inbound M1 (PR 4) bajo <c>cae_app_runtime</c> con contexto firmado. X es el Tenant del
/// Cliente empresarial (lector y Tenant propietario de las copias); Y, el Tenant de la Empresa contratista (Tenant
/// propietario de los originales, de su consentimiento único, de su confirmación de X y de la asignación de Ana al contrato:
/// B-09a2); Z, otro Tenant. Lo que prueba la base: EvidenciasInbound tiene RLS
/// forzada con la política de aislamiento; el runtime inserta y cambia solo el estado, nunca borra ni reescribe la copia, y
/// Soporte solo lee; el CHECK médico y el trigger impiden archivo en una evidencia de solo conclusión de aptitud; la lectura
/// entre Tenants deja pasar un tipo de salud solo si lleva la marca; el registro de verdad copia el binario al
/// almacenamiento de X con su huella y no abre nada en la médica; y revocar el consentimiento conserva las copias y deja la
/// lectura en cero filas. El resto de la lectura (sustituidos, Trabajadores eliminados o anonimizados, contexto firmado,
/// traza) sigue en LecturaInboundBajoRuntimeTests, y las cuatro condiciones de B-09a2 en
/// AsignacionYCorteLecturaInboundBajoRuntimeTests.
/// </summary>
public partial class EvidenciasInboundBajoRuntimeTests : IAsyncLifetime
{
    private static readonly byte[] ContenidoOriginal = "%PDF formación PRL de Ana"u8.ToArray();
    private static readonly byte[] ContenidoAptitud = "%PDF certificado de aptitud"u8.ToArray();
    private static readonly string HuellaOriginal = Convert.ToHexString(SHA256.HashData(ContenidoOriginal)).ToLowerInvariant();
    private sealed class MedidorDelVisor : IMedidorPaginasPdf
    {
        public Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Exito<IReadOnlyList<TamanoPaginaPdf>>([new(100, 100)]));
    }

    private static readonly string HuellaAptitud = Convert.ToHexString(SHA256.HashData(ContenidoAptitud)).ToLowerInvariant();

    public EvidenciasInboundBajoRuntimeTests(Xunit.Abstractions.ITestOutputHelper salida)
        : this(BaseDatosPostgresDePruebas.CadenaConexionUnica()) => _salida = salida;

    private EvidenciasInboundBajoRuntimeTests(string cadena) => _cadena = cadena;

    private readonly Xunit.Abstractions.ITestOutputHelper? _salida;

    private readonly string _cadena;
    private readonly string _rutaArchivos = Path.Combine(Path.GetTempPath(), $"caemanager-evidencias-{Guid.NewGuid():N}");
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();
    private readonly Tenant _lector = new("Tenant del Cliente empresarial");
    private readonly Tenant _contratista = new("Tenant de la Empresa contratista");
    private readonly Tenant _otro = new("Tenant de otro Cliente empresarial");
    private readonly Guid _usuarioLector = Guid.NewGuid();
    private readonly Guid _relevoLector = Guid.NewGuid();
    private readonly Guid _usuarioContratista = Guid.NewGuid();
    private readonly Guid _usuarioOtro = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private Guid _cliente;
    private ContratoAcceso _contrato = null!;
    private Guid _tipoFormacionX;
    private Guid _tipoAptitudX;
    // El consentimiento de Y que ampara la lectura (B-09a2). X no lo recibe: la base le devuelve como "AutorizacionId" el id
    // de su propio contrato, y eso es lo que guarda la evidencia.
    private Guid _consentimiento;
    private Guid _autorizacion;
    private Guid _ana;
    private Guid _formacion;
    private Guid _aptitudMarcada;
    private Guid _informeSinMarca;
    private string _referenciaOriginal = null!;
    private string _referenciaAptitud = null!;

    // Los tres tipos del Tenant TEC se piden: así el informe médico solo queda fuera por ser de salud.
    private static readonly PedidosDelCentroDePrueba.Tipo[] _pedidos =
    [
        PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.CertificadoAptitud,
        new("Informe médico", AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud),
    ];

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_lector.Id))
        {
            contexto.Tenants.AddRange(_lector, _contratista, _otro);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioLector, _lector.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _relevoLector, _lector.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioContratista, _contratista.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtro, _otro.Id, roles[Roles.Administrador]);

            var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
            var contratistaLocal = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del Cliente empresarial");
            contexto.Centros.Add(centro);
            // La prueba baja a un esquema anterior a ViaDeAltaCentro.
            contexto.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
            var formacionX = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
            var aptitudX = new TipoDocumento(TipoDocumento.NombreCertificadoAptitud, null, false, 2, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
            aptitudX.EstablecerSoloConclusionAptitud(true);
            contexto.TiposDocumento.AddRange(formacionX, aptitudX);
            await contexto.SaveChangesAsync();

            _contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            _contrato.VincularTenantContratista(_contratista.Id);
            contexto.ContratosAcceso.Add(_contrato);
            // DN-7: la lectura entre Tenants exige la línea Inbound vigente en X (LecturaInboundBajoRuntimeTests prueba el gate).
            contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorDelLector",
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
            await contexto.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(contexto, centro.Id, _pedidos);
            (_cliente, _tipoFormacionX, _tipoAptitudX) = (cliente.Id, formacionX.Id, aptitudX.Id);
        }

        // El original de verdad, cifrado con la clave del Tenant de la Empresa contratista en su carpeta.
        _referenciaOriginal = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream(ContenidoOriginal), "formacion.pdf");
        _referenciaAptitud = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream(ContenidoAptitud), "aptitud.pdf");

        await using (var contexto = Contexto(_contratista.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.Add(propia);
            var general = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
            var aptitud = new TipoDocumento(TipoDocumento.NombreCertificadoAptitud, null, false, 2, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
            aptitud.EstablecerSoloConclusionAptitud(true);
            var informe = new TipoDocumento("Informe médico", null, false, 3, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
            contexto.TiposDocumento.AddRange(general, aptitud, informe);
            await contexto.SaveChangesAsync();

            var ana = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            contexto.Trabajadores.Add(ana);
            await contexto.SaveChangesAsync();

            var documentos = new[]
            {
                Documento.DeTrabajador(ana.Id, general.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddYears(1)), _referenciaOriginal),
                Documento.DeTrabajador(ana.Id, aptitud.Id, _hoy.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddYears(1)), _referenciaAptitud),
                Documento.DeTrabajador(ana.Id, informe.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, $"{_contratista.Id:N}/informe.pdf"),
            };
            contexto.Documentos.AddRange(documentos);
            await contexto.SaveChangesAsync();
            (_formacion, _aptitudMarcada, _informeSinMarca) = (documentos[0].Id, documentos[1].Id, documentos[2].Id);
            _ana = ana.Id;
        }

        // B-09a2: la lectura de Y la abren su consentimiento, su confirmación de X y la asignación de Ana al contrato y a su
        // Centro, escritos bajo el runtime con el contexto firmado de Y. El "AutorizacionId" que devuelve la base, y que la
        // evidencia guarda, es el del contrato de X; el del consentimiento solo queda en la traza de Y.
        await using (var contexto = Contexto(_contratista.Id, _usuarioContratista))
        {
            // La siembra común solo contiene originales de Trabajador. Los escenarios con
            // originales de Empresa otorgan su elección expresa en OriginalDeTipoAsync.
            var consentimiento = ConsentimientoLecturaDocumental.Otorgar(_usuarioContratista, "v1", DateTime.UtcNow);
            contexto.ConsentimientosLecturaDocumental.Add(consentimiento);
            contexto.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_lector.Id, _usuarioContratista, DateTime.UtcNow));
            contexto.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, _contrato.Id, _contrato.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
            (_consentimiento, _autorizacion) = (consentimiento.Id, _contrato.Id);
        }

        // La asignación nace pendiente: el Tenant TCE la confirma para que dé lectura (C4).
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
    }

    [Fact]
    public async Task El_cierre_solo_acota_las_Asignaciones_de_su_contrato_y_conserva_el_ultimo_dia()
    {
        var segundo = ContratoAcceso.Crear(_contrato.ClienteEmpresarialId, _contrato.CentroId,
            _contrato.EmpresaContratistaId, _hoy.AddDays(-10), null, null, nombre: "Otra intervención");
        segundo.VincularTenantContratista(_contratista.Id);
        await using (var tce = Contexto(_lector.Id, _usuarioLector))
        {
            tce.ContratosAcceso.Add(segundo);
            await tce.SaveChangesAsync();
        }
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, segundo.Id, segundo.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await origen.SaveChangesAsync();
        }
        await using (var tce = Contexto(_lector.Id, _usuarioLector))
        {
            var contrato = await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id);
            contrato.Finalizar(_hoy.AddDays(-1), _hoy);
            await tce.SaveChangesAsync();
            (await tce.AsignacionesTrabajadorContratoAcceso.AnyAsync(a => a.TrabajadorId == _ana)).Should().BeFalse();
        }
        await using var control = Contexto(_contratista.Id, _usuarioContratista);
        var filas = await control.AsignacionesTrabajadorContratoAcceso.Where(a => a.TrabajadorId == _ana).ToListAsync();
        var anterior = filas.Single(a => a.ContratoAccesoId == _contrato.Id);
        anterior.FinPorCierre.Should().Be(_hoy.AddDays(-1));
        anterior.VigenteEn(_hoy.AddDays(-1)).Should().BeTrue();
        anterior.EstaVigente.Should().BeFalse();
        anterior.RetiradaPorUsuarioId.Should().BeNull();
        filas.Single(a => a.ContratoAccesoId == segundo.Id).EstaVigente.Should().BeTrue();
        (await control.Trabajadores.AnyAsync(t => t.Id == _ana)).Should().BeTrue();

        // El segundo contrato aún tiene una Asignación pendiente. Un cierre futuro
        // fija su día final sin confirmarla ni atribuir la retirada a la Empresa contratista.
        var fin = _hoy.AddDays(3);
        await using (var tce = Contexto(_lector.Id, _usuarioLector))
        {
            (await tce.ContratosAcceso.SingleAsync(c => c.Id == segundo.Id)).Finalizar(fin, _hoy);
            await tce.SaveChangesAsync();
        }
        var pendiente = await control.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync(a => a.ContratoAccesoId == segundo.Id);
        pendiente.Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        pendiente.FinPorCierre.Should().Be(fin);
        await ReversionInboundDePrueba.ExigirRechazoAsync(_cadena,
            new CaeManager.Migrations.PostgreSQL.Migrations.ConservaFinPorCierre(),
            "B095: la reversión perdería fechas de cierre de Asignaciones.");
        var reabrir = FluentActions.Awaiting(() => control.AsignacionesTrabajadorContratoAcceso
            .Where(a => a.Id == pendiente.Id)
            .ExecuteUpdateAsync(cambios => cambios.SetProperty(a => a.FinPorCierre, (DateOnly?)null)));
        (await reabrir.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await control.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync(a => a.Id == pendiente.Id))
            .FinPorCierre.Should().Be(fin);
        pendiente.VigenteEn(fin).Should().BeTrue();
        pendiente.VigenteEn(fin.AddDays(1)).Should().BeFalse();
        pendiente.RetiradaEnUtc.Should().BeNull();
        FluentActions.Invoking(() => pendiente.Retirar(_usuarioContratista, DiaDeNegocio.InicioEnUtc(fin.AddDays(1))))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task La_revision_de_identidad_separa_dos_clientes_empresariales_y_descarta_la_version_de_la_generacion_anterior()
    {
        var id = await RegistrarAsync(_formacion, _tipoFormacionX);
        Guid segundoId;
        Guid evidenciaSinOpcion;
        Guid segundaContraparte;
        await using (var propietario = Contexto(_lector.Id))
        {
            var otro = new Empresa("Segundo Cliente empresarial", "B12345674");
            segundaContraparte = otro.Id;
            var centro = new Centro(otro.Id, otro.Id, "Segundo Centro");
            propietario.Empresas.Add(otro);
            propietario.Centros.Add(centro);
            await propietario.SaveChangesAsync();
            var segundo = ContratoAcceso.Crear(otro.Id, centro.Id, _contrato.EmpresaContratistaId, _hoy.AddDays(-10), null, null);
            segundo.VincularTenantContratista(_contratista.Id);
            segundoId = segundo.Id;
            propietario.ContratosAcceso.Add(segundo);
            var ajuste = CaeManager.Domain.Inbound.Configuracion.ConfiguracionInboundTenant.PorOmision();
            ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
            propietario.ConfiguracionesInboundTenant.Add(ajuste);
            await propietario.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(propietario, centro.Id, _pedidos);
            var ahora = DateTime.UtcNow.AddHours(-1);
            var otra = EvidenciaInbound.Registrar(new(segundo.Id, _contratista.Id, _formacion, segundo.Id),
                _tipoFormacionX, new(_ana, "Ana Pérez", "12345678Z"), Vistas(_formacion).Emision, Vistas(_formacion).Vencimiento,
                false, null, new($"{_lector.Id:N}/segunda.pdf", new string('b', 64)), _usuarioLector, ahora, ahora);
            propietario.EvidenciasInbound.Add(otra);
            evidenciaSinOpcion = otra.Id;
            await propietario.SaveChangesAsync();
            await using var origen = Contexto(_contratista.Id, _usuarioContratista);
            origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, segundoId, centro.Id, _ana, _usuarioContratista, DateTime.UtcNow));
            await origen.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        var inicial = ana.Dni!;
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var pendientes = ((IEvidenciasInboundQueryContext)tce).PendientesDeIdentidad!;
        Task<Guid> Version(Guid evidencia) => tce.EvidenciasInbound.AsNoTracking().Where(e => e.Id == evidencia)
            .Select(e => e.Version).SingleAsync();
        async Task<bool> AceptadaEnRequerimientos() =>
            (await new LectorVeredictosTecEnBase(tec).VeredictosConEnlacesAsync())
                .Any(f => f.Veredicto.ContratoAccesoId == _contrato.Id && f.Veredicto.DocumentoOrigenId == _formacion);
        (await AceptadaEnRequerimientos()).Should().BeTrue();
        var sinOpcion = await Version(evidenciaSinOpcion);
        var antes = await Version(id);
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();
        (await pendientes.ToListAsync()).Should().Equal(id);
        (await AceptadaEnRequerimientos()).Should().BeFalse();
        var intermedia = await Version(id);
        intermedia.Should().NotBe(antes);
        ana.CorregirDocumentoIdentidad(inicial);
        await tec.SaveChangesAsync();
        (await Version(evidenciaSinOpcion)).Should().Be(sinOpcion);
        var actual = await Version(id);
        actual.Should().NotBe(intermedia).And.NotBe(antes);
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [_cliente, segundaContraparte]);
        var candidatas = await SujetoAcreditable.LocalizarAsync(_contratista.Id, _ana, tce, tce, cartera,
            new InvalidadorAlcanceInerte(), paraRegenerar: false, default);
        candidatas.Select(c => c.EvidenciaId).Should().Equal([evidenciaSinOpcion],
            "la aceptación más reciente en revisión no debe ocultar la válida del otro contrato con el mismo DNI");
        ValidarEvidenciaInboundCommand Orden(Guid version) => new(id, Vistas(_formacion), version) { PorCambioDeIdentidad = true, IdentidadVista = new(inicial) };
        var handler = CrearRevalidacion(tce, tce);
        (await handler.Handle(Orden(intermedia), default)).EsFallido.Should().BeTrue();
        (await pendientes.Distinct().ToListAsync()).Should().Equal(id);
        (await handler.Handle(Orden(actual), default)).EsExitoso.Should().BeTrue();
        (await AceptadaEnRequerimientos()).Should().BeTrue();
        (await pendientes.AnyAsync()).Should().BeFalse();
    }

    public async Task DisposeAsync()
    {
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadena);
        if (Directory.Exists(_rutaArchivos)) Directory.Delete(_rutaArchivos, recursive: true);
    }

    [Fact]
    public async Task EvidenciasInbound_tiene_RLS_forzada_con_la_politica_de_aislamiento()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."EvidenciasInbound"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Fact]
    public async Task El_runtime_inserta_y_cambia_solo_el_estado_nunca_borra_y_Soporte_solo_lee()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();

        async Task<bool> Tabla(string rol, string privilegio)
        {
            await using var orden = new NpgsqlCommand(
                "SELECT has_table_privilege(@rol, 'public.\"EvidenciasInbound\"', @privilegio)", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        async Task<bool> Columna(string rol, string columna)
        {
            await using var orden = new NpgsqlCommand(
                "SELECT has_column_privilege(@rol, 'public.\"EvidenciasInbound\"', @columna, 'UPDATE')", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("columna", columna);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        (await Tabla("cae_app_runtime", "SELECT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "INSERT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "DELETE")).Should().BeFalse("la retención (DI-11) no está decidida: ningún camino borra");
        (await Tabla("cae_app_runtime", "TRUNCATE")).Should().BeFalse();
        foreach (var columna in new[] { "Estado", "CausaRechazo", "MotivoRechazo", "RechazadaPorUsuarioId", "RechazadaEnUtc", "ValidadaPorUsuarioId", "ValidadaEnUtc", "Version" })
            (await Columna("cae_app_runtime", columna)).Should().BeTrue(columna);
        foreach (var columna in new[]
                 {
                     "TenantId", "TenantOrigenId", "DocumentoOrigenId", "AutorizacionId", "ContratoAccesoId", "TipoDocumentoId",
                     "SujetoNombre", "SujetoDocumentoIdentidad", "ArchivoUrl", "HuellaSha256", "SoloConclusionAptitud",
                     "ConclusionAptitud", "FechaEmision", "FechaVencimiento", "EstaEliminado", "EliminadoEnUtc",
                     "SubidoEnUtc", "EsRevalidacionPorCorte", "EvidenciaAnteriorId", "TuvoAceptacion",
                 })
            (await Columna("cae_app_runtime", columna)).Should().BeFalse($"{columna}: la copia y su procedencia no se reescriben");

        (await Tabla("cae_app_soporte", "SELECT")).Should().BeFalse();
        await using (var permisos = new NpgsqlCommand("""
            SELECT attname::text, has_column_privilege('cae_app_soporte', attrelid, attnum, 'SELECT')
            FROM pg_attribute
            WHERE attrelid = 'public."EvidenciasInbound"'::regclass AND attnum > 0 AND NOT attisdropped
            """, propietario))
        {
            await using var lector = await permisos.ExecuteReaderAsync();
            var privadas = new List<string>();
            while (await lector.ReadAsync())
                if (!lector.GetBoolean(1)) privadas.Add(lector.GetString(0));
            privadas.Should().BeEquivalentTo(["CriteriosIncumplidos", "IdentidadConfirmada"]);
        }
        foreach (var privilegio in new[] { "INSERT", "UPDATE", "DELETE" })
            (await Tabla("cae_app_soporte", privilegio)).Should().BeFalse($"Soporte: {privilegio}");
        foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
            (await Tabla("cae_app_aprovisionamiento", privilegio)).Should().BeFalse($"aprovisionamiento: {privilegio}");

        // Y de verdad bajo runtime con contexto firmado: DELETE y UPDATE de la instantánea responden 42501.
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        foreach (var sentencia in new[]
                 {
                     "DELETE FROM \"EvidenciasInbound\"",
                     "SELECT * FROM \"EnlacesVersionInbound\"",
                     "UPDATE \"EvidenciasInbound\" SET \"EvidenciaAnteriorId\" = NULL",
                     "UPDATE \"EvidenciasInbound\" SET \"SujetoNombre\" = 'Otra persona'",
                     "UPDATE \"EvidenciasInbound\" SET \"ArchivoUrl\" = NULL, \"HuellaSha256\" = NULL",
                     "UPDATE \"EvidenciasInbound\" SET \"EsRevalidacionPorCorte\" = true",
                     "UPDATE \"EvidenciasInbound\" SET \"SubidoEnUtc\" = pg_catalog.clock_timestamp()",
                 })
        {
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sentencia)).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sentencia);
        }
    }

    [Fact]
    public async Task Un_tipo_de_salud_marcado_se_lista_y_se_abre_y_uno_sin_marca_nunca()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        var documentos = await lector.DocumentosAutorizadosAsync(_contrato.Id);

        documentos.Select(d => d.DocumentoId).Should().BeEquivalentTo([_formacion, _aptitudMarcada],
            "el certificado de aptitud de un tipo marcado pasa; el informe médico, de un tipo de salud sin marca, no");
        documentos.Single(d => d.DocumentoId == _aptitudMarcada).SoloConclusionAptitud.Should().BeTrue();
        documentos.Single(d => d.DocumentoId == _formacion).SoloConclusionAptitud.Should().BeFalse();
        (await lector.ArchivoAutorizadoAsync(_contrato.Id, _aptitudMarcada)).Should().Be(
            new ArchivoInboundDto(
                _aptitudMarcada, _contratista.Id, _referenciaAptitud, SoloConclusionAptitud: true),
            "el validador abre el certificado, con el Tenant propietario y la marca que la base lee en la misma sentencia");
        (await lector.ArchivoAutorizadoAsync(_contrato.Id, _formacion))!.SoloConclusionAptitud.Should().BeFalse();
        (await lector.ArchivoAutorizadoAsync(_contrato.Id, _informeSinMarca)).Should().BeNull("ni pidiéndolo por su identificador");
    }

    /// <summary>
    /// Un tipo renombrado deja de leerse en el acto. El dominio le quita la marca; si la marca siguiera en la fila por otra vía,
    /// la función exige además el nombre exacto, el mismo literal que <see cref="TipoDocumento.NombreCertificadoAptitud"/>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_certificado_renombrado_deja_de_leerse_aunque_la_marca_siguiera_en_la_fila(bool porFueraDelDominio)
    {
        await using (var contexto = Contexto(_contratista.Id))
        {
            var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Nombre == TipoDocumento.NombreCertificadoAptitud);
            if (porFueraDelDominio)
                (await contexto.TiposDocumento.Where(t => t.Id == tipo.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.Nombre, "Informe clínico"))).Should().Be(1);
            else
            {
                tipo.Actualizar("Informe clínico", null, false, 2, tipo.Requerido, tipo.Naturaleza, null, "Informe clínico", null, null, null);
                await contexto.SaveChangesAsync();
            }
            (await contexto.TiposDocumento.Where(t => t.Id == tipo.Id).Select(t => t.SoloConclusionAptitud).SingleAsync())
                .Should().Be(porFueraDelDominio, "control: solo el dominio retira la marca");
        }

        await using var runtime = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(runtime);
        (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Select(d => d.DocumentoId).Should().Equal(_formacion);
        (await lector.ArchivoAutorizadoAsync(_contrato.Id, _aptitudMarcada)).Should().BeNull("tampoco se abre");
        (await CrearRegistro(runtime, runtime).Handle(new(_contrato.Id, _aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto,
            Vistas(_aptitudMarcada), HuellaVista: HuellaAptitud), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);

        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        (await EscalarAsync(propietario, "SELECT pg_get_functiondef('public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)'::regprocedure)"))
            .Should().BeOfType<string>().Which.Should().Contain($"td.\"Nombre\" = '{TipoDocumento.NombreCertificadoAptitud}'");
    }

    [Fact]
    public async Task La_marca_que_gobierna_la_lectura_es_la_del_tipo_del_Tenant_de_la_Empresa_contratista()
    {
        // En el catálogo del Tenant del Cliente empresarial, el certificado de aptitud sin marca. La lectura entre Tenants mira
        // solo el tipo del original.
        await using (var contexto = Contexto(_lector.Id))
        {
            (await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoAptitudX)).EstablecerSoloConclusionAptitud(false);
            await contexto.SaveChangesAsync();
        }

        await using var runtime = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(runtime);

        (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Select(d => d.DocumentoId).Should().BeEquivalentTo(
            [_formacion, _aptitudMarcada],
            "el tipo del Tenant de la Empresa contratista lleva la marca, aunque el del Tenant del Cliente empresarial no");
        (await lector.ArchivoAutorizadoAsync(_contrato.Id, _informeSinMarca)).Should().BeNull("tampoco se abre");
        (await lector.ArchivoAutorizadoAsync(_contrato.Id, _aptitudMarcada))!.SoloConclusionAptitud
            .Should().BeTrue("la marca de la apertura también es la del tipo del original");
    }

    [Fact]
    public async Task Un_INSERT_bajo_runtime_de_una_evidencia_con_archivo_de_un_tipo_marcado_lo_rechaza_el_trigger()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        contexto.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _contratista.Id, _formacion, _autorizacion), _tipoAptitudX,
            new EvidenciaInbound.Sujeto(Guid.NewGuid(), "Ana Pérez", "12345678Z"), _hoy.AddMonths(-2), null,
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{_lector.Id:N}/copia.pdf", new string('a', 64)), _usuarioLector, DateTime.UtcNow));

        var error = (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>().Subject;

        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.MessageText.Should().Contain("solo conclusión de aptitud");
        error.ConstraintName.Should().BeNull("lo rechaza el trigger, no un CHECK de la tabla");
    }

    [Fact]
    public async Task Una_segunda_evidencia_del_mismo_Documento_y_contrato_se_rechaza_en_el_handler_y_en_la_base()
    {
        await RegistrarAsync(_formacion, _tipoFormacionX);

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var almacen = Almacen(_lector.Id);
            var otra = await new RegistrarEvidenciaInboundCommandHandler(
                    contexto, contexto, contexto, contexto, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(contexto),
                    new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(almacen)), almacen,
                    new EvidenciaInboundRepository(contexto), contexto, TimeProvider.System, contexto,
                    NullLogger<RegistrarEvidenciaInboundCommandHandler>.Instance, new AutorizacionInboundQuePermite(),
                    new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), SerializarFechas(contexto), contexto, new VeredictoInboundRepository(contexto), contexto)
                .Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
            otra.Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
        }

        Directory.GetFiles(Path.Combine(_rutaArchivos, _lector.Id.ToString("N"))).Should().ContainSingle("la segunda no copió nada");

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            contexto.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new EvidenciaInbound.Procedencia(_contrato.Id, _contratista.Id, _formacion, _autorizacion), _tipoFormacionX,
                new EvidenciaInbound.Sujeto(Guid.NewGuid(), "Ana Pérez", "12345678Z"), _hoy.AddMonths(-2), null,
                soloConclusionAptitud: false, conclusion: null,
                new EvidenciaInbound.ArchivoCopiado($"{_lector.Id:N}/otra.pdf", new string('b', 64)), _usuarioLector, DateTime.UtcNow));

            var error = (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
                .Which.InnerException.Should().BeOfType<PostgresException>().Subject;
            (error.SqlState, error.ConstraintName).Should().Be(
                (PostgresErrorCodes.UniqueViolation, "IX_EvidenciasInbound_TenantId_Contrato_DocumentoOrigen"),
                "saltándose el handler, la base tampoco admite dos evidencias del mismo original en el mismo contrato");
        }
    }

    [Fact]
    public async Task El_CHECK_de_la_medica_exige_Trabajador_documento_de_identidad_y_una_de_las_tres_conclusiones()
    {
        var medica = await InsertarMedicaAsync(ConclusionAptitud.Apto);

        foreach (var (sentencia, motivo) in new[]
                 {
                     ($"UPDATE \"EvidenciasInbound\" SET \"TrabajadorOrigenId\" = NULL WHERE \"Id\" = '{medica}'", "sin Trabajador"),
                     ($"UPDATE \"EvidenciasInbound\" SET \"SujetoDocumentoIdentidad\" = NULL WHERE \"Id\" = '{medica}'", "sin documento de identidad"),
                     ($"UPDATE \"EvidenciasInbound\" SET \"ConclusionAptitud\" = 'Dudoso' WHERE \"Id\" = '{medica}'", "una conclusión que no existe"),
                 })
        {
            var error = await EjecutarComoPropietarioAsync(sentencia);
            error.Should().NotBeNull(motivo);
            (error!.SqlState, error.ConstraintName).Should().Be(
                (PostgresErrorCodes.CheckViolation, "CK_EvidenciasInbound_SujetoYConclusionDeLaMedica"), motivo);
        }

        (await EjecutarComoPropietarioAsync(
                $"UPDATE \"EvidenciasInbound\" SET \"SujetoDocumentoIdentidad\" = 'PAB123456' WHERE \"Id\" = '{medica}'"))
            .Should().BeNull("control: cualquier documento de identidad no vacío, un pasaporte también");
    }

    [Fact]
    public async Task La_marca_de_revalidacion_no_permite_duplicar_una_evidencia_ordinaria()
    {
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var ahora = DateTime.UtcNow;
        db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new(_contrato.Id, _contratista.Id, _formacion, _autorizacion), _tipoFormacionX,
            new(_ana, "Ana Pérez", "12345678Z"), Vistas(_formacion).Emision, Vistas(_formacion).Vencimiento,
            false, null, new($"{_lector.Id:N}/otra.pdf", new string('b', 64)), _usuarioLector, ahora, ahora, ahora.AddDays(-1)));

        var error = (await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>().Subject;
        (error.SqlState, error.ConstraintName).Should().Be(
            (PostgresErrorCodes.CheckViolation, "TR_EvidenciasInbound_RevalidacionPorCorte"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task La_evidencia_de_la_version_anterior_solo_se_recupera_si_el_original_supera_el_corte(bool posterior, bool enCorreccion)
    {
        if (!enCorreccion)
            await CambiarCierreDeEscrituraAsync(abrir: false);
        DateTime subida;
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
            subida = await origen.Documentos.Where(d => d.Id == _formacion).Select(d => d.CreadoEnUtc).SingleAsync();
        var corte = posterior ? subida.AddDays(-2) : subida;
        var alta = DiaDeNegocio.De(corte);
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
            var otra = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
            db.Empresas.Add(otra);
            contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-6));
            await db.SaveChangesAsync();
            contrato.RetirarParticipacion(contrato.EmpresaContratistaId, alta.AddDays(-1), _usuarioLector, corte.AddDays(-1));
            await db.SaveChangesAsync();
            contrato.AnadirParticipacion(contrato.EmpresaContratistaId, alta, TratamientoRequisitosReingreso.Rechazar, _usuarioLector, corte);
            await db.SaveChangesAsync();

            // Con ambos originales posteriores al corte, solo la conclusión «No apto» impide recuperar el certificado.
            if (posterior)
                (await EnCola()).Should().Contain(_aptitudMarcada);

            // La versión anterior registró las validaciones después del corte, sin la fecha del original.
            var noApto = EvidenciaInbound.Registrar(
                new(_contrato.Id, _contratista.Id, _aptitudMarcada, _autorizacion), _tipoAptitudX,
                new(_ana, "Ana Pérez", "12345678Z"), Vistas(_aptitudMarcada).Emision, Vistas(_aptitudMarcada).Vencimiento,
                true, ConclusionAptitud.NoApto, new($"{_lector.Id:N}/apto.pdf", new string('c', 64)), _usuarioLector, DateTime.UtcNow);
            if (enCorreccion)
                noApto.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuarioLector, DateTime.UtcNow);
            db.EvidenciasInbound.Add(noApto);
            db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new(_contrato.Id, _contratista.Id, _formacion, _autorizacion), _tipoFormacionX,
                new(_ana, "Ana Pérez", "12345678Z"), Vistas(_formacion).Emision, Vistas(_formacion).Vencimiento,
                false, null, new($"{_lector.Id:N}/anterior.pdf", Convert.ToHexString(SHA256.HashData(ContenidoOriginal)).ToLowerInvariant()),
                _usuarioLector, DateTime.UtcNow));
            await db.SaveChangesAsync();
        }

        async Task<Guid[]> EnCola()
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            var cola = new ObtenerColaValidacionInboundQueryHandler(db, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(db),
                db, db, db, db, db, new AutorizacionInboundQuePermite(), db);
            return (await cola.Handle(new(), CancellationToken.None)).Select(p => p.DocumentoOrigenId).ToArray();
        }

        async Task<int> VeredictosVisibles()
        {
            await using var db = Contexto(_contratista.Id, _usuarioContratista);
            return (await new LectorVeredictosTecEnBase(db).VeredictosAsync()).Count(v => v.DocumentoOrigenId == _formacion);
        }

        (await VeredictosVisibles()).Should().Be(0);
        var pendientes = await EnCola();
        pendientes.Should().NotContain(_aptitudMarcada);
        pendientes.Contains(_formacion).Should().Be(posterior);
        var comando = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) };
        Guid id;
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            var certificado = new RegistrarVeredictoInboundCommand(_contrato.Id, _aptitudMarcada, _tipoAptitudX, Vistas(_aptitudMarcada), HuellaAptitud);
            (await RegistroPrevio(db, Alcance()).Handle(certificado, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
            var previo = await RegistroPrevio(db, Alcance()).Handle(comando, CancellationToken.None);
            if (!posterior)
            {
                previo.Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
                return;
            }
            previo.EsExitoso.Should().BeTrue();
            id = previo.Valor;
        }

        (await EnCola()).Should().BeEmpty();
        (await VeredictosVisibles()).Should().Be(0);
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            var resultado = await CrearRegistro(db, db).Handle(
                new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), VeredictoId: id), CancellationToken.None);
            resultado.EsExitoso.Should().BeTrue();
            var par = await db.EvidenciasInbound.AsNoTracking().Where(e => e.DocumentoOrigenId == _formacion).ToListAsync();
            par.Should().HaveCount(2);
            par.Single(e => !e.EsRevalidacionPorCorte).SubidoEnUtc.Should().BeNull();
            var nueva = par.Single(e => e.EsRevalidacionPorCorte);
            nueva.SubidoEnUtc.Should().Be(subida);
            var veredicto = await db.VeredictosInbound.AsNoTracking().SingleAsync(v => v.Id == id);
            veredicto.EvidenciaId.Should().Be(nueva.Id);
            var decisiones = await ((IPlantillasRequisitosQueryContext)db).ValidacionesMaterializadas([_contrato.Id]).ToListAsync();
            decisiones.Should().ContainSingle().Which.Should().Be(
                new ValidacionMaterializadaInbound(nueva.Id, veredicto.RegistradoEnUtc, nueva.ValidadaEnUtc));
            var plantillas = (IPlantillasRequisitosQueryContext)db;
            var anteriorId = par.Single(e => !e.EsRevalidacionPorCorte).Id;
            (await plantillas.ValidacionesMaterializadas([_contrato.Id], [anteriorId]).ToListAsync()).Should().BeEmpty();
            (await plantillas.ValidacionesMaterializadas([_contrato.Id], [nueva.Id]).ToListAsync()).Should().Equal(decisiones);
        }
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            var ajenas = await ((IPlantillasRequisitosQueryContext)origen).ValidacionesMaterializadas([_contrato.Id]).ToListAsync();
            ajenas.Should().BeEmpty();
        }
        (await VeredictosVisibles()).Should().Be(1);
        (await EnCola()).Should().BeEmpty();
    }

    [Fact]
    public async Task Registrar_copia_al_Tenant_del_Cliente_empresarial_la_no_medica_y_el_certificado_con_su_conclusion()
    {
        var noMedica = await RegistrarAsync(_formacion, _tipoFormacionX);
        var medica = await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.AptoConRestricciones);

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var copia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == noMedica);
        copia.TenantId.Should().Be(_lector.Id);
        (copia.TenantOrigenId, copia.DocumentoOrigenId, copia.AutorizacionId, copia.ContratoAccesoId)
            .Should().Be((_contratista.Id, _formacion, _autorizacion, _contrato.Id));
        copia.ArchivoUrl.Should().StartWith($"{_lector.Id:N}/").And.NotBe(_referenciaOriginal);
        copia.HuellaSha256.Should().Be(Convert.ToHexString(SHA256.HashData(ContenidoOriginal)).ToLowerInvariant());
        await using (var abierta = await Almacen(_lector.Id).AbrirAsync(copia.ArchivoUrl!))
        {
            using var memoria = new MemoryStream();
            await abierta.CopyToAsync(memoria);
            memoria.ToArray().Should().Equal(ContenidoOriginal, "la copia se descifra con la clave del Tenant del Cliente empresarial");
        }

        var conclusion = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == medica);
        (conclusion.SoloConclusionAptitud, conclusion.ConclusionAptitud, conclusion.HuellaSha256).Should().Be(
            (true, ConclusionAptitud.AptoConRestricciones, Convert.ToHexString(SHA256.HashData(ContenidoAptitud)).ToLowerInvariant()));
        conclusion.ArchivoUrl.Should().StartWith($"{_lector.Id:N}/").And.NotBe(_referenciaAptitud);
        await using (var abierto = await Almacen(_lector.Id).AbrirAsync(conclusion.ArchivoUrl!))
        {
            using var memoria = new MemoryStream();
            await abierto.CopyToAsync(memoria);
            memoria.ToArray().Should().Equal(ContenidoAptitud);
        }
        (conclusion.SujetoNombre, conclusion.SujetoDocumentoIdentidad).Should().Be(("Ana Pérez", "12345678Z"));

        (await AccesosEnElTenantPropietarioAsync()).Where(a => a.Tipo == TipoAccesoLecturaInbound.Apertura)
            .Select(a => a.DocumentoId).Should().BeEquivalentTo([_formacion, _aptitudMarcada], "cada copia deja su traza de apertura");
        Directory.GetFiles(Path.Combine(_rutaArchivos, _lector.Id.ToString("N"))).Should().HaveCount(2);

        await using (var otro = Contexto(_otro.Id, _usuarioOtro))
            (await otro.EvidenciasInbound.IgnoreQueryFilters().CountAsync()).Should().Be(0, "otro Tenant TCE no ve la copia del certificado");
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.EvidenciasInbound.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            (await new LectorVeredictosTecEnBase(tec).VeredictosAsync()).Select(v => v.DocumentoOrigenId)
                .Should().Equal([_formacion], "la conclusión de aptitud no se revela al Tenant TEC");
        }
    }

    [Fact]
    public async Task Con_una_plaza_de_pool_el_rollback_del_veredicto_conserva_las_trazas_confirmadas()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector, plazasPool: 1, conReintentos: true);
        var falloDeGuardado = new InvalidOperationException("Fallo de prueba despu?s de guardar y antes de confirmar.");
        var unidad = new UnidadDeTrabajoDePrueba(async ct =>
        {
            await contexto.SaveChangesAsync(ct);
            throw falloDeGuardado;
        });

        Func<Task> registrar = () => CrearRegistro(contexto, unidad)
            .Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        (await registrar.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(falloDeGuardado);

        (await contexto.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        var trazas = await AccesosEnElTenantPropietarioAsync();
        trazas.Count(a => a.Tipo == TipoAccesoLecturaInbound.Listado).Should().Be(2,
            "ambos listados se confirmaron fuera de la transacci?n que se deshizo");
        trazas.Should().ContainSingle(a => a.Tipo == TipoAccesoLecturaInbound.Apertura && a.DocumentoId == _formacion);
        Directory.GetFiles(Path.Combine(_rutaArchivos, _lector.Id.ToString("N"))).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_antes_del_commit_tras_guardar_deshace_la_evidencia_y_elimina_su_copia()
    {
        var falloDeConfirmacion = new InvalidOperationException("Fallo de prueba antes del COMMIT.");
        await using var contexto = Contexto(_lector.Id, _usuarioLector, extra: new FalloAntesDelCommit(falloDeConfirmacion));
        var filasGuardadas = 0;
        var unidad = new UnidadDeTrabajoDePrueba(async ct => filasGuardadas = await contexto.SaveChangesAsync(ct));
        Func<Task> comando = () => CrearRegistro(contexto, unidad)
            .Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);

        (await comando.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(falloDeConfirmacion);

        filasGuardadas.Should().BeGreaterThan(0, "el guardado del registro terminó antes del fallo de confirmación");
        await using var verificacion = Contexto(_lector.Id, _usuarioLector);
        (await verificacion.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        Directory.GetFiles(Path.Combine(_rutaArchivos, _lector.Id.ToString("N"))).Should().BeEmpty();
    }

    [Fact]
    public async Task La_cola_de_trabajo_solo_abre_los_originales_del_Centro_elegido()
    {
        var otro = new Centro(_cliente, _cliente, "Segundo Centro del mismo Cliente empresarial");
        var segundo = ContratoAcceso.Crear(_cliente, otro.Id, _contrato.EmpresaContratistaId, _hoy.AddDays(-10), null, null);
        segundo.VincularTenantContratista(_contratista.Id);
        await using (var alta = Contexto(_lector.Id, _usuarioLector))
        {
            alta.Centros.Add(otro);
            alta.ContratosAcceso.Add(segundo);
            await alta.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(alta, otro.Id, _pedidos);
        }
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, segundo.Id, otro.Id, _ana, _usuarioContratista, TimeProvider.System.GetUtcNow().UtcDateTime));
            await origen.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        var permisos = new AutorizacionInboundQuePermite();
        var invalidador = new InvalidadorAlcanceInerte();
        var actor = new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector));
        using var servicios = new ServiceCollection()
            .AddSingleton<MediatR.IRequestHandler<LineaInboundVigenteQuery, bool>>(
                new LineaInboundVigenteQueryHandler(db, tenant, TimeProvider.System))
            .AddSingleton<MediatR.IRequestHandler<ObtenerPrevisionAccesoInboundQuery, PrevisionAccesoInboundDto?>>(s =>
                new ObtenerPrevisionAccesoInboundQueryHandler(db, db, db, db, Alcance(), permisos,
                    new MediatR.Mediator(s), invalidador, tenant, Usuario()))
            .AddSingleton<MediatR.IRequestHandler<ObtenerColaValidacionInboundQuery, IReadOnlyList<DocumentoPendienteInboundDto>>>(
                new ObtenerColaValidacionInboundQueryHandler(db, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(db),
                    db, db, db, db, db, permisos, db, actorAuditoria: actor))
            .BuildServiceProvider();
        var cola = new ObtenerColaTrabajoInboundQueryHandler(permisos, Alcance(), db, new MediatR.Mediator(servicios),
            tenant, Usuario(), invalidador, new DisponibilidadColaInicioInbound(() => "true"), actor, TimeProvider.System);
        var regla = new SimulacionPlazosValidacionInbound(InicioPlazoValidacionInbound.SubidaOriginal,
            TimeSpan.FromDays(2), TimeSpan.FromHours(4), []);
        var resultado = await cola.Handle(new(_contrato.CentroId, 7, regla), CancellationToken.None);
        var pendientes = resultado!.Tareas.Select(t => t.Validacion).OfType<ValidacionPendienteTrabajoDto>().ToList();
        pendientes.Should().Contain(t => t.DocumentoOrigenId == _formacion && t.PlazoSimulado!.LimiteUtc.HasValue);
        pendientes.Should().OnlyContain(t => t.ContratoAccesoId == _contrato.Id);

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var lecturas = await tec.AccesosLecturaInbound.AsNoTracking().Select(a => a.ContratoAccesoId).ToListAsync();
        lecturas.Should().ContainSingle().Which.Should().Be(_contrato.Id);
        // Control positivo. El otro Centro también podía leer el mismo original.
        var segunda = await cola.Handle(new(otro.Id, 7), CancellationToken.None);
        segunda!.Tareas.Should().Contain(t => t.Validacion != null && t.Validacion.ContratoAccesoId == segundo.Id
            && t.Validacion.DocumentoOrigenId == _formacion && t.Validacion.PlazoSimulado == null);
    }

    [Fact]
    public async Task El_alta_especifica_rechaza_el_sello_si_otra_sesion_valida_durante_la_consulta_del_nombre()
    {
        var vista = await RegistrarRechazadaAsync();
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            await PedidosDelCentroDePrueba.RetirarAsync(db, _contrato.CentroId);
            var formacion = await db.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
            plantilla.AnadirRequisito(formacion, null, new(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija,
                12, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            db.PlantillasRequisitos.Add(plantilla);
            await db.SaveChangesAsync();
        }

        var alta = new CrearRequisitoPropioCommand(plantilla.Id, "Permiso del Centro", AmbitoAplicacion.Trabajador, null, null,
            new(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro), plantilla.Version);
        await using var escritura = Contexto(_lector.Id, _usuarioLector, conAuditoria: true);
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        // El sello incluye el día de Madrid. Solo debe invalidarlo el cambio de la evidencia.
        var reloj = new RelojDePrueba.RelojFijo(DateTimeOffset.UtcNow);
        using var servicios = new ServiceCollection()
            .AddSingleton<MediatR.IRequestHandler<LineaInboundVigenteQuery, bool>>(
                new LineaInboundVigenteQueryHandler(escritura, tenant, reloj))
            .AddSingleton<MediatR.IRequestHandler<ObtenerImpactoRequisitoInboundQuery, ImpactoRequisitoInboundDto?>>(proveedor =>
                new ObtenerImpactoRequisitoInboundQueryHandler(escritura, escritura, escritura, escritura, Alcance(),
                    new AutorizacionInboundQuePermite(), new MediatR.Mediator(proveedor), reloj,
                    new InvalidadorAlcanceInerte(), Usuario(), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), tenant))
            .BuildServiceProvider();
        var mediador = new MediatR.Mediator(servicios);
        var previa = (await mediador.Send(alta.ConsultaDeImpacto()))!;
        previa.PerdidasDeAcceso.Should().Be(0);
        var tipos = new TiposDuranteAlta(escritura, async () =>
        {
            await using var otra = Contexto(_lector.Id, _usuarioLector);
            (await otra.EvidenciasInbound.SingleAsync(e => e.Id == vista.Id)).Validar(_usuarioLector, reloj.GetUtcNow().UtcDateTime);
            await otra.SaveChangesAsync();
        });
        var crear = new CrearRequisitoPropioCommandHandler(new PlantillaRequisitosRepository(escritura), tipos, Alcance(),
            escritura, new AutorizacionInboundQuePermite(), new TransaccionDeComando(escritura), new InvalidadorAlcanceInerte(), mediador);

        var resultado = await crear.Handle(alta with { PerdidasConfirmadas = 0, SelloConfirmado = previa.SelloDelImpacto }, default);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        var actual = (await mediador.Send(alta.ConsultaDeImpacto()))!;
        actual.PerdidasDeAcceso.Should().Be(1);
        await using var lectura = Contexto(_lector.Id, _usuarioLector);
        (await lectura.TiposDocumento.AnyAsync(t => t.Nombre == alta.Nombre)).Should().BeFalse();
        (await lectura.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync(p => p.Id == plantilla.Id))
            .Requisitos.Should().ContainSingle();

        // El sello de la consulta de pantalla sirve dentro de la transacción solo tras confirmar el nuevo conjunto.
        await lectura.Database.OpenConnectionAsync();
        var conexion = (NpgsqlConnection)lectura.Database.GetDbConnection();
        var contratoRetenido = new SondaRetencionAlta(conexion, _contrato.Id,
            """SELECT "Id" FROM public."ContratosAcceso" WHERE "Id" = @id FOR KEY SHARE NOWAIT""");
        var evidenciaRetenida = new SondaRetencionAlta(conexion, vista.Id,
            """SELECT "Id" FROM public."EvidenciasInbound" WHERE "Id" = @id FOR NO KEY UPDATE NOWAIT""");
        var unidad = new UnidadDeTrabajoDePrueba(async ct =>
        {
            // Una nueva evidencia y un cambio de veredicto deben esperar incluso después de comparar el sello.
            await contratoRetenido.ComprobarBloqueoAsync();
            await evidenciaRetenida.ComprobarBloqueoAsync();
            return await escritura.SaveChangesAsync(ct);
        });
        var confirmado = new CrearRequisitoPropioCommandHandler(new PlantillaRequisitosRepository(escritura),
            new TipoDocumentoRepository(escritura), Alcance(), unidad, new AutorizacionInboundQuePermite(),
            new TransaccionDeComando(escritura), new InvalidadorAlcanceInerte(), mediador);
        (await confirmado.Handle(alta with { PerdidasConfirmadas = 1, SelloConfirmado = actual.SelloDelImpacto }, default))
            .EsExitoso.Should().BeTrue();
        await contratoRetenido.ComprobarLiberacionAsync();
        await evidenciaRetenida.ComprobarLiberacionAsync();
    }

    [Fact]
    public async Task La_previa_de_impacto_excluye_un_rechazo_posterior_sin_modificar_la_evidencia()
    {
        var evidencia = await RegistrarAsync(_formacion, _tipoFormacionX);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
            var formacion = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
            plantilla.AnadirRequisito(formacion, requisitoBase: null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            contexto.PlantillasRequisitos.Add(plantilla);
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_lector.Id, _usuarioLector);
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        var reloj = new RelojDePrueba.RelojFijo(DateTimeOffset.UtcNow);
        using var servicios = new ServiceCollection()
            .AddSingleton<MediatR.IRequestHandler<LineaInboundVigenteQuery, bool>>(
                new LineaInboundVigenteQueryHandler(lectura, tenant, reloj))
            .BuildServiceProvider();
        var previa = new ObtenerImpactoRequisitoInboundQueryHandler(
            lectura, lectura, lectura, lectura, Alcance(), new AutorizacionInboundQuePermite(),
            new MediatR.Mediator(servicios), reloj, new InvalidadorAlcanceInerte(), Usuario(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), tenant);
        var consulta = new ObtenerImpactoRequisitoInboundQuery(plantilla.Id, plantilla.Requisitos.Single().Id, plantilla.Version);
        (await previa.Handle(consulta, CancellationToken.None))!.TotalOriginalesEnContratos.Should().Be(1);
        lectura.ChangeTracker.Entries().Should().BeEmpty();

        var alta = new ObtenerImpactoRequisitoInboundQuery(plantilla.Id, Guid.Empty, plantilla.Version)
        {
            AmbitoDelAlta = AmbitoAplicacion.Trabajador,
            AltaEspecifica = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento,
                null, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro)
        };
        (await previa.Handle(alta, CancellationToken.None))!.PerdidasDeAcceso.Should().Be(1);
        await using (var otro = Contexto(_otro.Id, _usuarioOtro))
        {
            // Mismas capacidades y línea de ensayo. El contexto firmado de otro Tenant propietario no ve la plantilla.
            var ajena = new ObtenerImpactoRequisitoInboundQueryHandler(
                otro, otro, otro, otro, Alcance(), new AutorizacionInboundQuePermite(),
                new MediatR.Mediator(servicios), reloj, new InvalidadorAlcanceInerte(),
                new CurrentUserServiceFalso(_usuarioOtro, Roles.GestorCae, tenantOrigenId: _otro.Id),
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioOtro)), new TenantActualAmbiental { TenantId = _otro.Id });
            (await ajena.Handle(alta, CancellationToken.None)).Should().BeNull();
        }

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        var vista = await LeerEvidenciaAsync(evidencia);
        (await CrearRechazo(gestion).Handle(new(vista.Id, CausaRechazoEvidenciaInbound.DatosErroneos,
            "El nombre no coincide", vista.Version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await previa.Handle(consulta, CancellationToken.None))!.TotalOriginalesEnContratos.Should().Be(0);
    }

    [Fact]
    public async Task La_cola_distingue_sustituciones_encadenadas_de_otro_original_y_no_enlaza_salud()
    {
        var validada = await RegistrarAsync(_formacion, _tipoFormacionX);
        await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var primero = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        var certificado = await tec.Documentos.SingleAsync(d => d.Id == _aptitudMarcada);
        async Task<Documento> Version(Documento anterior, bool sustituye)
        {
            var nueva = Documento.DeTrabajador(_ana, anterior.TipoDocumentoId, _hoy,
                VigenciaDocumento.VenceEl(_hoy.AddYears(2)), $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
            tec.Documentos.Add(nueva);
            await tec.SaveChangesAsync();
            if (sustituye)
            {
                anterior.SustituirPor(nueva, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                await tec.SaveChangesAsync();
            }
            return nueva;
        }

        var segunda = await Version(primero, true);
        var tercera = await Version(segunda, true);
        var independiente = await Version(tercera, false);
        var salud = await Version(certificado, true);
        var visibles = await new LectorVeredictosTecEnBase(tec).VeredictosAsync();
        visibles.Select(v => v.DocumentoOrigenId).Should().Equal([_formacion],
            "el veredicto del original sustituido sigue visible y la aceptación de solo conclusión sigue oculta");
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
        var otra = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
        db.Empresas.Add(otra);
        contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-6));
        await db.SaveChangesAsync();
        var lector = new LectorDocumentosInboundEnBase(db);
        var originales = await lector.DocumentosAutorizadosAsync(_contrato.Id);
        originales.Single(d => d.DocumentoId == tercera.Id).EvidenciaAnteriorId.Should().Be(validada);
        originales.Single(d => d.DocumentoId == independiente.Id).EvidenciaAnteriorId.Should().BeNull();
        originales.Single(d => d.DocumentoId == salud.Id).EvidenciaAnteriorId.Should().BeNull();
        var cola = new ObtenerColaValidacionInboundQueryHandler(db, Alcance(), Usuario(), lector,
            db, db, db, db, db, new AutorizacionInboundQuePermite(), db);
        var filas = await cola.Handle(new(), default);
        filas.Where(f => f.NuevaVersionEnRevision).Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(tercera.Id);
        filas.Select(f => f.DocumentoOrigenId).Should().BeEquivalentTo([tercera.Id, independiente.Id, salud.Id]);
        (await db.EvidenciasInbound.SingleAsync(e => e.Id == validada)).Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);

        var corte = primero.CreadoEnUtc;
        var alta = DiaDeNegocio.De(corte);
        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, alta.AddDays(-1), _usuarioLector, corte.AddDays(-1));
        await db.SaveChangesAsync();
        contrato.AnadirParticipacion(contrato.EmpresaContratistaId, alta, TratamientoRequisitosReingreso.Limpiar, _usuarioLector, corte);
        await db.SaveChangesAsync();
        var trasElCorte = await lector.DocumentosAutorizadosAsync(_contrato.Id);
        trasElCorte.Single(d => d.DocumentoId == tercera.Id).EvidenciaAnteriorId.Should().BeNull();
        (await cola.Handle(new(), default)).Single(f => f.DocumentoOrigenId == tercera.Id).NuevaVersionEnRevision.Should().BeFalse();
    }

    [Fact]
    public async Task Incompleto_se_materializa_bajo_runtime_con_la_misma_causa_y_el_mismo_motivo()
    {
        var rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo. El segundo.");
        var comando = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion),
            Convert.ToHexString(SHA256.HashData(ContenidoOriginal)).ToLowerInvariant(), rechazo);
        await using var contexto = AbrirContexto();
        await using var origen = Contexto(_contratista.Id, _usuarioContratista);
        var subida = await origen.Documentos.Where(d => d.Id == _formacion).Select(d => d.CreadoEnUtc).SingleAsync();
        contexto.PendientesValidacionInbound.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, _formacion),
            _ana, _tipoFormacionX, DateTime.UtcNow, subida));
        await contexto.SaveChangesAsync();
        static Task<int> ContarAsync(CaeManagerDbContext db, DateTime corte) =>
            PendientesSinVeredicto.AlCorte(db.PendientesValidacionInbound, db.ContratosAcceso,
                db.EvidenciasInbound, db.VeredictosInbound, corte).CountAsync();
        var alta = await RegistroPrevio(contexto, Alcance()).Handle(comando, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        (await ContarAsync(contexto, DateTime.UtcNow)).Should().Be(1);
        (await contexto.EvidenciasInbound.AnyAsync()).Should().BeFalse();

        // El disparador contrasta también el alta real de la evidencia con el fin de la ventana.
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        await using var cola = AbrirContexto();
        var materializar = CrearMaterializacion(cola, cola, TimeProvider.System);
        var estado = new ObtenerEstadoVeredictoInboundQueryHandler(new AutorizacionInboundQuePermite(), cola, Alcance(), Usuario(), cola);
        (await estado.Handle(new(alta.Valor), CancellationToken.None)).Should().Be(EstadoVeredictoInbound.EnVentana);
        var resultado = await materializar.Handle(new MaterializarVeredictosInboundCommand(alta.Valor), CancellationToken.None);
        resultado.Valor.Should().Be(1);
        (await estado.Handle(new(alta.Valor), CancellationToken.None)).Should().Be(EstadoVeredictoInbound.Materializado);

        await using var lectura = AbrirContexto();
        var veredicto = await lectura.VeredictosInbound.SingleAsync(v => v.Id == alta.Valor);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        var instante = veredicto.MaterializadoEnUtc!.Value;
        var actividad = await ActividadAsync();
        actividad.Manuales.Incompletas.Should().Be(1);
        actividad.OriginalesConTiempoMedible.Should().Be(1);
        actividad.MediaSegundosDesdeSubidaHastaVeredicto!.Value.Should().BeApproximately(
            (veredicto.RegistradoEnUtc - subida).TotalSeconds, 0.00001);
        actividad.Manuales.Rechazadas.Should().Be(1);
        actividad.Manuales.Total.Should().Be(1);
        actividad.PorLote.Total.Should().Be(0);
        (await ContarAsync(lectura, instante.AddMilliseconds(-1))).Should().Be(1);
        (await ContarAsync(lectura, instante)).Should().Be(0);
        (await lectura.PendientesValidacionInbound.SingleAsync()).EstaPendiente.Should().BeTrue();
        (veredicto.CausaRechazo, veredicto.MotivoRechazo).Should().Be((rechazo.Causa, rechazo.Motivo));
        var evidencia = await lectura.EvidenciasInbound.SingleAsync(e => e.Id == veredicto.EvidenciaId);
        (evidencia.Estado, evidencia.CausaRechazo, evidencia.MotivoRechazo).Should().Be(
            (EstadoEvidenciaInbound.Rechazada, rechazo.Causa, rechazo.Motivo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_veredicto_lleva_la_huella_del_archivo_entregado_bajo_runtime(bool rechazar)
    {
        var siguiente = "%PDF formación PRL de Ana, segunda entrega"u8.ToArray();
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            var original = await origen.Documentos.SingleAsync(d => d.Id == _formacion);
            original.AdjuntarArchivo(await Almacen(_contratista.Id).GuardarAsync(new MemoryStream(siguiente), "formacion.pdf"));
            await origen.SaveChangesAsync();
        }

        var comando = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion),
            Huella(ContenidoOriginal), rechazar ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.") : null)
        { IdentidadVista = new("12345678Z") };
        await using var contexto = AbrirContexto();

        (await RegistroPrevio(contexto, Alcance()).Handle(comando, CancellationToken.None))
            .Error.Should().Be(VeredictoInboundErrores.ArchivoNoExaminado);
        (await contexto.VeredictosInbound.AnyAsync()).Should().BeFalse();
        (await RegistroPrevio(contexto, Alcance()).Handle(comando with { HuellaVista = Huella(siguiente), IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, Huella(siguiente)) }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        (await contexto.VeredictosInbound.SingleAsync()).HuellaOriginalSha256.Should().Be(Huella(siguiente));
    }

    [Fact]
    public async Task Si_otro_contexto_descarta_primero_la_cola_materializa_el_siguiente_sin_reintentar_el_descarte()
    {
        // Situamos las altas en el pasado para que la evidencia nazca después de la ventana con el reloj real.
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var plazo = VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1);
        await reloj.AvanzarAsync(-plazo);
        await using var otro = AbrirContexto();
        var objeto = new VeredictoInbound.Objeto(_contrato.Id, _contratista.Id, Guid.NewGuid(), null,
            _tipoFormacionX, _hoy.AddDays(2), null);
        var primero = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _usuarioLector, reloj.AhoraUtc.AddSeconds(-1));
        otro.VeredictosInbound.Add(primero);
        await otro.SaveChangesAsync();
        var comando = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) };
        var siguiente = await RegistroPrevio(otro, Alcance(), reloj: reloj).Handle(comando, CancellationToken.None);
        siguiente.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(plazo);

        await using var cola = AbrirContexto();
        var unidad = new UnidadDeTrabajoDePrueba(async ct =>
        {
            // La cola ya leyó la fila en ventana. El otro contexto confirma justo antes de su UPDATE.
            var actual = await otro.VeredictosInbound.SingleAsync(v => v.Id == primero.Id, ct);
            actual.Descartar(reloj.AhoraUtc);
            await otro.SaveChangesAsync(ct);
            return await cola.SaveChangesAsync(ct);
        });
        var resultado = await CrearMaterializacion(cola, unidad, reloj).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(1);
        cola.ChangeTracker.HasChanges().Should().BeFalse();
        var estados = await cola.VeredictosInbound.AsNoTracking().ToDictionaryAsync(v => v.Id, v => v.Estado);
        estados[primero.Id].Should().Be(EstadoVeredictoInbound.Descartado);
        estados[siguiente.Valor].Should().Be(EstadoVeredictoInbound.Materializado);
    }

    private MaterializarVeredictosInboundCommandHandler CrearMaterializacion(CaeManagerDbContext cola, IUnitOfWork unidad,
        TimeProvider reloj, IAlcanceDatosService? alcance = null, ILectorDocumentosInbound? lector = null) =>
        new(new AutorizacionInboundQuePermite(), cola, alcance ?? Alcance(), Usuario(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), cola, new VeredictoInboundRepository(cola),
            CrearRegistro(cola, cola, alcance, reloj: reloj, lector: lector), unidad, cola, reloj,
            NullLogger<MaterializarVeredictosInboundCommandHandler>.Instance);

    [Fact]
    public async Task Un_fallo_despues_del_commit_conserva_el_archivo_de_la_evidencia_confirmada()
    {
        var falloDeCierre = new InvalidOperationException("Fallo de prueba después del COMMIT.");
        await using var contexto = Contexto(_lector.Id, _usuarioLector, extra: new FalloDespuesDelCommit(falloDeCierre));
        Func<Task> comando = () => CrearRegistro(contexto, contexto)
            .Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);

        (await comando.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(falloDeCierre);

        await using var verificacion = Contexto(_lector.Id, _usuarioLector);
        var evidencia = await verificacion.EvidenciasInbound.SingleAsync();
        await using var archivo = await Almacen(_lector.Id).AbrirAsync(evidencia.ArchivoUrl!);
        using var contenido = new MemoryStream();
        await archivo.CopyToAsync(contenido);
        contenido.ToArray().Should().Equal(ContenidoOriginal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registrar_y_revalidar_deniegan_el_veredicto_si_la_cartera_se_revoca_durante_la_espera(bool revalidar)
    {
        var vista = revalidar ? await RegistrarRechazadaAsync() : null;
        var listadosPrevios = (await AccesosEnElTenantPropietarioAsync()).Count(a => a.Tipo == TipoAccesoLecturaInbound.Listado);
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var alcance = new CarteraMemoizada(_cliente);
        var resultado = await CambiarMientrasEsperaElBloqueoAsync<Result>(
            async () => vista is not null
                ? await CrearRevalidacion(contexto, contexto, alcance, alcance).Handle(new(vista.Id, Vistas(_formacion), vista.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None)
                : await CrearRegistro(contexto, contexto, alcance, alcance)
                    .Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None),
            _ =>
            {
                alcance.Revocar();
                return Task.CompletedTask;
            });

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        (await AccesosEnElTenantPropietarioAsync()).Count(a => a.Tipo == TipoAccesoLecturaInbound.Listado)
            .Should().Be(listadosPrevios + (revalidar ? 1 : 2),
                "el listado previo al bloqueo confirma su traza y Registrar también hace un listado inicial");
        var evidencias = await contexto.EvidenciasInbound.AsNoTracking().ToListAsync();
        if (revalidar)
            evidencias.Should().ContainSingle().Which.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        else
            evidencias.Should().BeEmpty();
    }

    [Fact]
    public async Task Revalidar_usa_el_estado_confirmado_mientras_esperaba_y_no_intenta_guardar()
    {
        var vista = await RegistrarRechazadaAsync();
        var unidad = new UnidadDeTrabajoDePrueba(_ => throw new InvalidOperationException("No se debe intentar guardar."));
        await using var contexto = Contexto(_lector.Id, _usuarioLector);

        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => CrearRevalidacion(contexto, unidad).Handle(new(vista.Id, Vistas(_formacion), vista.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None),
            async _ =>
            {
                await using var otroContexto = Contexto(_lector.Id, _usuarioLector);
                var vigente = await otroContexto.EvidenciasInbound.SingleAsync(e => e.Id == vista.Id);
                vigente.Validar(_usuarioLector, DateTime.UtcNow);
                await otroContexto.SaveChangesAsync();
            },
            // Aceptar exige la procedencia con FOR SHARE sobre el original: el bloqueo de la prueba no debe impedirlo.
            bloqueoDeLaPrueba: ModoBloqueoPrueba.KeyShare);

        resultado.Error.Should().Be(EvidenciaInboundErrores.EstadoNoAdmite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_correccion_sin_confirmar_hace_esperar_al_veredicto_y_este_responde_conflicto(bool revalidar)
    {
        var vista = revalidar ? await RegistrarRechazadaAsync() : null;
        var listadosPrevios = (await AccesosEnElTenantPropietarioAsync()).Count(a => a.Tipo == TipoAccesoLecturaInbound.Listado);
        await using var correccion = Contexto(_contratista.Id, _usuarioContratista);
        await using var transaccion = await correccion.Database.BeginTransactionAsync();
        var original = await correccion.Documentos.SingleAsync(d => d.Id == _formacion);
        original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddYears(2)));
        await correccion.SaveChangesAsync(); // El UPDATE bloquea la fila del Documento original.
        var pid = Pid(correccion);

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var unidad = new UnidadDeTrabajoDePrueba(_ => throw new InvalidOperationException("El veredicto no debe llegar a guardar."));
        Task<Result> veredicto = DarVeredictoAsync();
        try
        {
            (await EsperaAlBloqueanteAsync(pid)).Should().BeTrue("el veredicto espera la fila que actualiza la correcci?n");
            veredicto.IsCompleted.Should().BeFalse();
            (await AccesosEnElTenantPropietarioAsync()).Count(a => a.Tipo == TipoAccesoLecturaInbound.Listado)
                .Should().Be(listadosPrevios + (revalidar ? 1 : 2), "el listado vio las fechas previas y ya confirm? su traza");
        }
        finally
        {
            await transaccion.CommitAsync();
            await ((Task)veredicto).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        (await veredicto).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var evidencias = await contexto.EvidenciasInbound.AsNoTracking().ToListAsync();
        if (revalidar)
            evidencias.Should().ContainSingle().Which.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
        else
            evidencias.Should().BeEmpty();
        var trazas = await AccesosEnElTenantPropietarioAsync();
        trazas.Count(a => a.Tipo == TipoAccesoLecturaInbound.Listado).Should().Be(listadosPrevios + (revalidar ? 1 : 2));
        trazas.Should().Contain(a =>
            a.Tipo == TipoAccesoLecturaInbound.Listado && a.ContratoAccesoId == _contrato.Id && a.UsuarioId == _usuarioLector,
            "el listado previo al conflicto queda registrado en el Tenant propietario");
        Directory.GetFiles(Path.Combine(_rutaArchivos, _lector.Id.ToString("N")))
            .Should().HaveCount(revalidar ? 1 : 0, "solo queda la copia de la evidencia rechazada que ya exist?a");

        async Task<Result> DarVeredictoAsync() => vista is not null
            ? await CrearRevalidacion(contexto, unidad).Handle(new(vista.Id, Vistas(_formacion), vista.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None)
            : await CrearRegistro(contexto, unidad)
                .Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
    }

    [Theory]
    [InlineData("sin fecha")]
    [InlineData("simultánea")]
    [InlineData("directa")]
    [InlineData("otro tipo")]
    [InlineData("rechazada vencida")]
    [InlineData("pendiente vencida")]
    [InlineData("pendiente borrada")]
    [InlineData("rechazada borrada")]
    public async Task La_aceptacion_de_azul_releva_el_historico_aunque_falte_la_intermedia(string caso)
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var a = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        var primera = await AceptarComoAzul(a, _tipoFormacionX, caso == "sin fecha");
        var anterior = a;
        if (caso is "pendiente vencida" or "pendiente borrada")
            anterior = await Sustituir(a, -1);
        if (caso is "rechazada vencida" or "rechazada borrada")
        {
            anterior = await Sustituir(a, -1);
            var rechazada = await AceptarComoAzul(anterior, _tipoFormacionX, false);
            tce.EvidenciasInbound.Local.Single(e => e.Id == rechazada)
                .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuarioLector, DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }
        if (caso == "otro tipo")
        {
            var otro = new TipoDocumento("Otro tipo", null, false, 3, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            tce.TiposDocumento.Add(otro);
            await tce.SaveChangesAsync();
            anterior = await Sustituir(a, 6);
            await AceptarComoAzul(anterior, otro.Id, false);
        }
        var borrada = caso is "pendiente borrada" or "rechazada borrada";
        if (borrada)
        {
            anterior.MarcarComoEliminado(_usuarioContratista);
            await tec.SaveChangesAsync();
        }
        // Decisión del 2026-12-18: tras borrar la intermedia, el alta no sustituye a nada y no
        // releva a la aceptación de A; las dos evidencias se valoran por separado.
        var ultima = await Sustituir(anterior, 2, !borrada);
        (await Vencimiento()).Should().Be(a.FechaVencimiento);
        var aceptada = await AceptarComoAzul(ultima, _tipoFormacionX, false);
        if (borrada)
        {
            (await tce.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == aceptada))
                .EvidenciaAnteriorId.Should().BeNull();
            return;
        }
        tce.EvidenciasInbound.Local.Single(e => e.Id == aceptada).EvidenciaAnteriorId.Should().Be(primera);
        (await tce.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == aceptada))
            .EvidenciaAnteriorId.Should().Be(primera);
        (await Vencimiento()).Should().Be(ultima.FechaVencimiento);
        var visibles = await new LectorVeredictosTecEnBase(tec).VeredictosConEnlacesAsync();
        visibles.Single(f => f.Veredicto.DocumentoOrigenId == ultima.Id).DocumentoAnteriorId.Should().Be(a.Id);
        var contrato = await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id);
        contrato.Suspender();
        await tce.SaveChangesAsync();
        (await new LectorVeredictosTecEnBase(tec).VeredictosConEnlacesAsync()).Should().BeEmpty();
        ultima.MarcarComoEliminado(_usuarioContratista);
        await tec.SaveChangesAsync();
        (await tec.Documentos.AsNoTracking().AnyAsync(d => d.Id == ultima.Id)).Should().BeFalse();
        contrato.Reanudar();
        await tce.SaveChangesAsync();
        var baja = (await new LectorVeredictosTecEnBase(tec).VeredictosConEnlacesAsync())
            .Single(f => f.Veredicto.DocumentoOrigenId == ultima.Id);
        baja.Baja!.TipoDocumentoId.Should().Be(a.TipoDocumentoId);
        baja.DocumentoAnteriorId.Should().Be(a.Id);
        (await Vencimiento()).Should().Be(ultima.FechaVencimiento);

        // La reversión debe fallar antes de perder el vínculo. Una vez retirada la aceptación,
        // Down y Up vuelven a reconstruir la cadena sin registrar otra evidencia.
        await using var propietario = Contexto(_lector.Id);
        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        var migracion = new OriginalValidadoInbound();
        var generador = propietario.GetService<IMigrationsSqlGenerator>();
        await transaccion.CreateSavepointAsync("antes_de_revertir");
        var error = await Assert.ThrowsAsync<PostgresException>(() => Aplicar(migracion.DownOperations));
        error.ConstraintName.Should().Be("CK_Reversion_SinSustitucionesAceptadas");
        await transaccion.RollbackToSavepointAsync("antes_de_revertir");
        var copia = await propietario.EvidenciasInbound.SingleAsync(e => e.Id == aceptada);
        copia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuarioLector, DateTime.UtcNow);
        await propietario.SaveChangesAsync();
        await Aplicar(migracion.DownOperations);
        if (borrada)
        {
            // Situación anterior al Up: ya no quedan B ni la referencia de A a B.
            await propietario.Documentos.IgnoreQueryFilters().Where(d => d.TenantId == _contratista.Id && d.Id == a.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.SustituidoPorDocumentoId, (Guid?)null)
                    .SetProperty(d => d.SustituidoEnUtc, (DateTime?)null)
                    .SetProperty(d => d.MotivoSustitucion, (MotivoSustitucionDocumento?)null));
            (await propietario.Documentos.IgnoreQueryFilters()
                .Where(d => d.TenantId == _contratista.Id && d.Id == anterior.Id).ExecuteDeleteAsync()).Should().Be(1);
        }
        if (caso == "simultánea")
        {
            // Si la precisión guardada no permite ordenar la aceptación y la sustitución, no inventar un enlace.
            await propietario.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "EvidenciasInbound" SET "ValidadaEnUtc" =
                    (SELECT "SustituidoEnUtc" FROM "Documentos" WHERE "TenantId" = {_contratista.Id} AND "Id" = {a.Id})
                 WHERE "Id" = {primera}
                """);
        }
        await Aplicar(migracion.UpOperations);
        var reconstruida = await propietario.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == aceptada);
        reconstruida.EvidenciaAnteriorId.Should().Be(caso == "simultánea" ? null : primera);
        await transaccion.RollbackAsync();

        async Task Aplicar(IReadOnlyList<MigrationOperation> operaciones)
        {
            foreach (var comando in generador.Generate(operaciones))
            {
                await using var orden = propietario.Database.GetDbConnection().CreateCommand();
                orden.Transaction = transaccion.GetDbTransaction();
                orden.CommandText = comando.CommandText;
                await orden.ExecuteNonQueryAsync();
            }
        }

        async Task<DateOnly?> Vencimiento()
        {
            var nivel = new NivelRequisitoExigido([new(ModoVigenciaRequisito.LaPoneElDocumento, null)],
                "Formación", 0, false, new HashSet<Guid> { _tipoFormacionX }, new HashSet<Guid>())
            { AceptadaDesdeUtc = null };
            return ValoradorRequisitoInbound.Evaluar([new("Formación", _tipoFormacionX, [nivel])],
                await tce.EvidenciasInbound.AsNoTracking().ToListAsync(), _hoy, SujetoDelRequisitoInbound.Trabajador)
                .Single().Resultado.Vencimiento;
        }

        async Task<Guid> AceptarComoAzul(Documento documento, Guid tipo, bool historica)
        {
            var evidencia = EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, documento.Id, _autorizacion),
                tipo, new(_ana, "Ana Pérez", "12345678Z"), documento.FechaEmision, documento.FechaVencimiento,
                false, null, new($"{_lector.Id:N}/{documento.Id:N}.pdf", new string('b', 64)),
                _usuarioLector, DateTime.UtcNow, historica ? null : documento.CreadoEnUtc);
            tce.EvidenciasInbound.Add(evidencia);
            await tce.SaveChangesAsync();
            return evidencia.Id;
        }

        async Task<Documento> Sustituir(Documento original, int meses, bool renovar = true)
        {
            var nuevo = Documento.DeTrabajador(_ana, original.TipoDocumentoId, meses < 0 ? _hoy.AddMonths(-2) : _hoy,
                VigenciaDocumento.VenceEl(_hoy.AddMonths(meses)), $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
            tec.Documentos.Add(nuevo);
            await tec.SaveChangesAsync();
            if (renovar)
            {
                original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                await tec.SaveChangesAsync();
            }
            return nuevo;
        }
    }

    [Fact]
    public async Task Aceptar_una_evidencia_exige_READ_COMMITTED()
    {
        // Con otra instantánea se aceptaría con un consentimiento ya revocado.
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await tce.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        tce.EvidenciasInbound.Add(EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, _formacion, _autorizacion),
            _tipoFormacionX, new(_ana, "Ana Pérez", "12345678Z"), _hoy, _hoy.AddMonths(6),
            false, null, new($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", new string('b', 64)),
            _usuarioLector, DateTime.UtcNow, DateTime.UtcNow));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => tce.SaveChangesAsync());
        error.GetBaseException().Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("25000");
    }

    [Fact]
    public async Task La_migracion_se_detiene_ante_una_aceptada_de_un_contrato_sin_Tenant_TEC()
    {
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var propietario = Contexto(_lector.Id);
        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        var migracion = new OriginalValidadoInbound();
        await AplicarAsync(migracion.DownOperations);
        // El vínculo es irreversible en el producto: solo se retira aquí, para reproducir una fila ajena a él.
        await propietario.Database.ExecuteSqlInterpolatedAsync($"""
            ALTER TABLE public."ContratosAcceso" DISABLE TRIGGER USER;
            """);
        (await propietario.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public."ContratosAcceso" SET "TenantContratistaId" = NULL WHERE "Id" = {_contrato.Id}
            """)).Should().Be(1);

        var error = await Assert.ThrowsAsync<PostgresException>(() => AplicarAsync(migracion.UpOperations));

        error.ConstraintName.Should().Be("CK_Migracion_AceptadasConProcedencia");

        async Task AplicarAsync(IReadOnlyList<MigrationOperation> operaciones)
        {
            foreach (var comando in propietario.GetService<IMigrationsSqlGenerator>().Generate(operaciones))
            {
                await using var orden = propietario.Database.GetDbConnection().CreateCommand();
                orden.Transaction = transaccion.GetDbTransaction();
                orden.CommandText = comando.CommandText;
                await orden.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task El_historico_no_enlaza_en_circulo_una_cadena_malformada_con_dos_raices()
    {
        // A→B→C→B y D→C: desde A se recorrería B→C y desde D, C→B; cada raíz por separado no ve el ciclo entero.
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var b = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        var nuevos = Enumerable.Range(1, 3).Select(i => Documento.DeTrabajador(_ana, b.TipoDocumentoId, _hoy,
            VigenciaDocumento.VenceEl(_hoy.AddMonths(i)), $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf")).ToArray();
        tec.Documentos.AddRange(nuevos);
        await tec.SaveChangesAsync();
        var (a, c, d) = (nuevos[0], nuevos[1], nuevos[2]);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        foreach (var documento in new[] { b, c })
            tce.EvidenciasInbound.Add(EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, documento.Id, _autorizacion),
                _tipoFormacionX, new(_ana, "Ana Pérez", "12345678Z"), documento.FechaEmision, documento.FechaVencimiento,
                false, null, new($"{_lector.Id:N}/{documento.Id:N}.pdf", new string('b', 64)),
                _usuarioLector, DateTime.UtcNow, documento.CreadoEnUtc));
        await tce.SaveChangesAsync();

        await using var propietario = Contexto(_lector.Id);
        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        var migracion = new OriginalValidadoInbound();
        await AplicarAsync(migracion.DownOperations);
        foreach (var (anterior, nuevo) in new[] { (a, b), (d, c), (b, c), (c, b) })
            (await propietario.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Documentos" SET "SustituidoPorDocumentoId" = {nuevo.Id}, "SustituidoEnUtc" = clock_timestamp(), "MotivoSustitucion" = 1
                 WHERE "TenantId" = {_contratista.Id} AND "Id" = {anterior.Id}
                """)).Should().Be(1);
        await AplicarAsync(migracion.UpOperations);

        (await propietario.EvidenciasInbound.AsNoTracking().Select(e => e.EvidenciaAnteriorId).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(anterior => anterior == null);
        await transaccion.RollbackAsync();

        async Task AplicarAsync(IReadOnlyList<MigrationOperation> operaciones)
        {
            foreach (var comando in propietario.GetService<IMigrationsSqlGenerator>().Generate(operaciones))
            {
                await using var orden = propietario.Database.GetDbConnection().CreateCommand();
                orden.Transaction = transaccion.GetDbTransaction();
                orden.CommandText = comando.CommandText;
                await orden.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task El_enlace_se_fija_al_sustituir_y_el_rechazo_posterior_no_permite_purgar_el_original()
    {
        var primera = await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var a = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        var independiente = Documento.DeTrabajador(_ana, a.TipoDocumentoId, _hoy,
            VigenciaDocumento.VenceEl(_hoy.AddMonths(3)), $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
        var c = Documento.DeTrabajador(_ana, a.TipoDocumentoId, _hoy,
            VigenciaDocumento.VenceEl(_hoy.AddMonths(2)), $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
        tec.Documentos.AddRange(independiente, c);
        await tec.SaveChangesAsync();
        a.SustituirPor(c, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        await tec.SaveChangesAsync();

        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var previa = await tce.EvidenciasInbound.SingleAsync(e => e.Id == primera);
        previa.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuarioLector, DateTime.UtcNow);
        await tce.SaveChangesAsync();
        var copia = EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, c.Id, _autorizacion),
            _tipoFormacionX, new(_ana, "Ana Pérez", "12345678Z"), c.FechaEmision, c.FechaVencimiento,
            false, null, new($"{_lector.Id:N}/{c.Id:N}.pdf", new string('b', 64)),
            _usuarioLector, DateTime.UtcNow, c.CreadoEnUtc);
        tce.EvidenciasInbound.Add(copia);
        await tce.SaveChangesAsync();
        copia.EvidenciaAnteriorId.Should().Be(primera);

        // Un alta independiente del mismo tipo y titular no sustituye a nada: no releva (Q13).
        var otra = EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, independiente.Id, _autorizacion),
            _tipoFormacionX, new(_ana, "Ana Pérez", "12345678Z"), independiente.FechaEmision, independiente.FechaVencimiento,
            false, null, new($"{_lector.Id:N}/{independiente.Id:N}.pdf", new string('b', 64)),
            _usuarioLector, DateTime.UtcNow, independiente.CreadoEnUtc);
        tce.EvidenciasInbound.Add(otra);
        await tce.SaveChangesAsync();
        otra.EvidenciaAnteriorId.Should().BeNull();

        await using var propietario = Contexto(_contratista.Id);
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            propietario.Documentos.Where(d => d.Id == a.Id).ExecuteDeleteAsync());
        error.ConstraintName.Should().Be("CK_Documentos_OriginalValidado");
    }

    [Theory]
    [InlineData("inventado")]
    [InlineData("ilegible")]
    [InlineData("ilegible y sustituido")]
    public async Task Una_evidencia_de_un_original_que_el_contrato_no_deja_leer_se_rechaza_sin_contar_nada_de_el(string caso)
    {
        // Un id inventado, un original real de Ana cuyo tipo no autoriza el contrato y ese mismo original ya sustituido.
        var origen = caso == "inventado" ? Guid.NewGuid() : _informeSinMarca;
        if (caso == "ilegible y sustituido")
        {
            await using var conexion = new NpgsqlConnection(_cadena);
            await conexion.OpenAsync();
            await using var sustituir = new NpgsqlCommand(
                """
                UPDATE public."Documentos" SET "SustituidoEnUtc" = now(), "SustituidoPorDocumentoId" = @nuevo, "MotivoSustitucion" = 1 WHERE "Id" = @id
                """, conexion);
            sustituir.Parameters.AddWithValue("nuevo", _formacion);
            sustituir.Parameters.AddWithValue("id", origen);
            (await sustituir.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await using var tce = Contexto(_lector.Id, _usuarioLector);
        tce.EvidenciasInbound.Add(EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, origen, _autorizacion),
            _tipoFormacionX, new(_ana, "Ana Pérez", "12345678Z"), _hoy, _hoy.AddMonths(6),
            false, null, new($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", new string('b', 64)),
            _usuarioLector, DateTime.UtcNow, DateTime.UtcNow));

        // La misma respuesta en los tres casos: no distingue un original inexistente de uno ajeno o ya sustituido.
        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => tce.SaveChangesAsync());
        var rechazo = error.InnerException!.InnerException.Should().BeOfType<PostgresException>().Subject;
        (rechazo.SqlState, rechazo.ConstraintName).Should().Be(("42501", "CK_EvidenciasInbound_OrigenNoDisponible"));
    }
    [Theory]
    [InlineData("emision")]
    [InlineData("sinCaducidad")]
    public async Task La_aceptacion_impide_editar_las_condiciones_del_original(string cambio)
    {
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var original = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        var version = original.Version;
        if (cambio == "emision")
            original.CorregirVigencia(original.FechaEmision.AddDays(-1), original.Vigencia);
        else
            original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.NoCaduca);

        await Assert.ThrowsAsync<DocumentoValidadoException>(() => tec.SaveChangesAsync());
        (await tec.Documentos.AsNoTracking().SingleAsync(d => d.Id == _formacion)).Version.Should().Be(version);
    }

    [Fact]
    public async Task La_aceptacion_permite_notas_datos_internos_y_anonimizacion()
    {
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var original = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        var tipo = await tec.TiposDocumento.SingleAsync(t => t.Id == original.TipoDocumentoId);
        tipo.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Todos);
        original.ActualizarComentarios("Nota interna");
        original.EstablecerDatosAdicionales(tipo, 8, NivelFormacionPrl.Basico, true);
        await tec.SaveChangesAsync();
        var guardado = await tec.Documentos.AsNoTracking().SingleAsync(d => d.Id == _formacion);
        guardado.Comentarios.Should().Be("Nota interna");
        guardado.Horas.Should().Be(8);
        guardado.Nivel.Should().Be(NivelFormacionPrl.Basico);
        guardado.EsRenuncia.Should().BeTrue();
        original.Anonimizar(DateTime.UtcNow).Should().Be(_referenciaOriginal);
        await tec.SaveChangesAsync();
        var purgado = await tec.Documentos.AsNoTracking().SingleAsync(d => d.Id == _formacion);
        purgado.AnonimizadoEnUtc.Should().NotBeNull();
        purgado.ArchivoUrl.Should().BeNull();
        purgado.Comentarios.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_aceptacion_que_deja_de_ser_visible_sigue_impidiendo_editar(bool finContrato)
    {
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var lector = new LectorVeredictosTecEnBase(tec);
        (await lector.VeredictosAsync()).Should().ContainSingle();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        if (finContrato)
        {
            (await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id)).Finalizar(_hoy);
            await tce.SaveChangesAsync();
        }
        else
        {
            (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Retirar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }
        (await lector.VeredictosAsync()).Should().BeEmpty();
        var original = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        original.CorregirVigencia(_hoy, VigenciaDocumento.NoCaduca);
        await Assert.ThrowsAsync<DocumentoValidadoException>(() => tec.SaveChangesAsync());
        (await tec.Documentos.AsNoTracking().SingleAsync(d => d.Id == _formacion)).FechaEmision.Should().Be(Vistas(_formacion).Emision);
        var copia = await tce.EvidenciasInbound.AsNoTracking().SingleAsync();
        copia.FechaEmision.Should().Be(Vistas(_formacion).Emision);
        copia.FechaVencimiento.Should().Be(Vistas(_formacion).Vencimiento);
    }

    [Fact]
    public async Task La_firma_de_la_ranura_azul_puede_terminar_sin_alterar_la_copia_acreditada()
    {
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var copia = await tce.EvidenciasInbound.AsNoTracking().SingleAsync();
        var firma = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream("%PDF firmado"u8.ToArray()), "firma.pdf");
        // El UPDATE de la versión desplegada no conoce la comprobación nueva.
        (await tec.Documentos.Where(d => d.Id == _formacion)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ArchivoUrl, firma)
                .SetProperty(d => d.FechaVencimiento, _hoy.AddMonths(1)))).Should().Be(1);
        (await tec.Documentos.AsNoTracking().SingleAsync(d => d.Id == _formacion)).ArchivoUrl.Should().Be(firma);
        var acreditada = await tce.EvidenciasInbound.AsNoTracking().SingleAsync();
        acreditada.ArchivoUrl.Should().Be(copia.ArchivoUrl);
        acreditada.HuellaSha256.Should().Be(copia.HuellaSha256);
        acreditada.FechaVencimiento.Should().Be(copia.FechaVencimiento);
        var nivel = new NivelRequisitoExigido([new(ModoVigenciaRequisito.LaPoneElDocumento, null)],
            "Formación", 0, false, new HashSet<Guid> { _tipoFormacionX }, new HashSet<Guid>())
        { AceptadaDesdeUtc = null };
        ValoradorRequisitoInbound.Evaluar([new("Formación", _tipoFormacionX, [nivel])],
            [acreditada], _hoy, SujetoDelRequisitoInbound.Trabajador).Single().Resultado.Vencimiento
            .Should().Be(copia.FechaVencimiento);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task La_correccion_espera_y_se_rechaza_aunque_la_aceptacion_no_sea_visible(bool revalidar, bool soloConclusion)
    {
        var documentoId = soloConclusion ? _aptitudMarcada : _formacion;
        var fechasVistas = Vistas(documentoId);
        var vista = revalidar ? await RegistrarRechazadaAsync() : null;
        var pausa = new PausaAntesDelCommit();
        await using var contexto = Contexto(_lector.Id, _usuarioLector, extra: pausa);
        await using var correccion = Contexto(_contratista.Id, _usuarioContratista);
        var original = await correccion.Documentos.SingleAsync(d => d.Id == documentoId);
        var vencimientoNuevo = _hoy.AddYears(2);
        original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(vencimientoNuevo));

        var veredicto = DarVeredictoAsync();
        Task<int>? guardado = null;
        try
        {
            var pid = await pausa.Alcanzada.Task.WaitAsync(TimeSpan.FromSeconds(30));
            guardado = correccion.SaveChangesAsync();
            (await EsperaAlBloqueanteAsync(pid)).Should().BeTrue("el UPDATE de la corrección espera al bloqueo del veredicto");
            guardado.IsCompleted.Should().BeFalse();
        }
        finally
        {
            pausa.Soltar.TrySetResult();
            await ((Task)veredicto).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (guardado is not null)
                await ((Task)guardado).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        (await veredicto).EsExitoso.Should().BeTrue();
        await Assert.ThrowsAsync<DocumentoValidadoException>(() => guardado!);
        var evidencia = await contexto.EvidenciasInbound.AsNoTracking().SingleAsync();
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.FechaVencimiento.Should().Be(fechasVistas.Vencimiento);
        if (soloConclusion)
        {
            evidencia.ConclusionAptitud.Should().Be(ConclusionAptitud.Apto);
            evidencia.ArchivoUrl.Should().NotBeNull();
        }
        (await correccion.Documentos.AsNoTracking().SingleAsync(d => d.Id == documentoId)).FechaVencimiento
            .Should().Be(fechasVistas.Vencimiento);

        async Task<Result> DarVeredictoAsync() => vista is not null
            ? await CrearRevalidacion(contexto, contexto).Handle(new(vista.Id, fechasVistas, vista.Version) { IdentidadVista = new("12345678Z") }, CancellationToken.None)
            : await CrearRegistro(contexto, contexto).Handle(new(_contrato.Id, documentoId,
                soloConclusion ? _tipoAptitudX : _tipoFormacionX, soloConclusion ? ConclusionAptitud.Apto : null, fechasVistas,
                HuellaVista: soloConclusion ? HuellaAptitud : HuellaOriginal)
            { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, documentoId, soloConclusion ? HuellaAptitud : HuellaOriginal) }, CancellationToken.None);
    }

    [Fact]
    public async Task Dos_registros_concurrentes_del_mismo_Documento_devuelven_exito_y_ya_registrada()
    {
        var pausa = new PausaAntesDelCommit();
        await using var primero = Contexto(_lector.Id, _usuarioLector, extra: pausa);
        await using var segundo = Contexto(_lector.Id, _usuarioLector);
        var comando = new RegistrarEvidenciaInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion),
            HuellaVista: HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) };

        var confirmado = CrearRegistro(primero, primero).Handle(comando, CancellationToken.None);
        Task<Result<Guid>>? duplicado = null;
        try
        {
            var pid = await pausa.Alcanzada.Task.WaitAsync(TimeSpan.FromSeconds(30));
            duplicado = CrearRegistro(segundo, segundo).Handle(comando, CancellationToken.None);
            (await EsperaAlBloqueanteAsync(pid)).Should().BeTrue("el segundo registro supera el primer AnyAsync mientras la primera inserción sigue sin confirmar");
            duplicado.IsCompleted.Should().BeFalse();
        }
        finally
        {
            pausa.Soltar.TrySetResult();
            await ((Task)confirmado).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (duplicado is not null)
                await ((Task)duplicado).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        var resultado = await confirmado;
        resultado.EsExitoso.Should().BeTrue();
        (await duplicado!).Error.Should().Be(EvidenciaInboundErrores.YaRegistrada);
        var evidencia = await segundo.EvidenciasInbound.AsNoTracking().SingleAsync();
        evidencia.Id.Should().Be(resultado.Valor);
        Directory.GetFiles(Path.Combine(_rutaArchivos, _lector.Id.ToString("N")))
            .Should().ContainSingle().Which.Should().Be(Path.GetFullPath(Path.Combine(_rutaArchivos, evidencia.ArchivoUrl!)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_firma_confirmada_durante_la_espera_descarta_la_copia_del_binario_anterior(bool certificado)
    {
        var (documento, tipo) = certificado ? (_aptitudMarcada, _tipoAptitudX) : (_formacion, _tipoFormacionX);
        var firmado = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream("%PDF firmado"u8.ToArray()), "firmado.pdf");
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => CrearRegistro(contexto, contexto)
                .Handle(new(_contrato.Id, documento, tipo, certificado ? ConclusionAptitud.Apto : null, Vistas(documento),
                    HuellaVista: certificado ? HuellaAptitud : HuellaOriginal)
                { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, documento, certificado ? HuellaAptitud : HuellaOriginal) }, CancellationToken.None),
            async propietario =>
            {
                var original = await propietario.Documentos.SingleAsync(d => d.Id == documento);
                // La firma en campo adjunta un binario nuevo a la misma fila, con las fechas intactas.
                original.AdjuntarArchivo(firmado);
                await propietario.SaveChangesAsync();
            }, documento: documento);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await contexto.EvidenciasInbound.AsNoTracking().ToListAsync()).Should().BeEmpty();
        Directory.GetFiles(Path.Combine(_rutaArchivos, _lector.Id.ToString("N"))).Should().BeEmpty();
    }

    [Fact]
    public async Task El_bloqueo_SQL_tiene_el_mismo_acceso_documental_que_el_listado_y_no_deja_traza()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await using var propietario = Contexto(_contratista.Id, _usuarioContratista);
        var original = await propietario.Documentos.AsNoTracking().SingleAsync(d => d.Id == _formacion);
        (await LeerFechasBloqueadasAsync(contexto, _formacion, _referenciaOriginal)).Should().ContainSingle()
            .Which.Should().Be(new FechasDocumentoOriginalBloqueado(original.FechaEmision, original.FechaVencimiento, ArchivoCoincide: true));
        (await LeerFechasBloqueadasAsync(contexto, _formacion, $"{_contratista.Id:N}/otra.pdf"))
            .Should().ContainSingle().Which.ArchivoCoincide.Should().BeFalse();
        (await LeerFechasBloqueadasAsync(contexto, _aptitudMarcada, _referenciaAptitud))
            .Should().ContainSingle().Which.ArchivoCoincide.Should().BeFalse("el veredicto previo, el lote y la sombra no copian un certificado");
        (await LeerCertificadoBloqueadoAsync(contexto, _aptitudMarcada, _referenciaAptitud))
            .Should().ContainSingle().Which.ArchivoCoincide.Should().BeTrue("el registro con conclusión sí");
        (await LeerCertificadoBloqueadoAsync(contexto, _aptitudMarcada, _referenciaOriginal))
            .Should().ContainSingle().Which.ArchivoCoincide.Should().BeFalse("otro archivo");
        (await LeerCertificadoBloqueadoAsync(contexto, _formacion, _referenciaOriginal))
            .Should().ContainSingle().Which.ArchivoCoincide.Should().BeFalse("el tipo del original no está marcado");
        (await LeerCertificadoBloqueadoAsync(contexto, _informeSinMarca)).Should().BeEmpty("un informe médico sigue denegado");
        (await LeerFechasBloqueadasAsync(contexto, _informeSinMarca)).Should().BeEmpty("el contrato es legible y el Documento queda fuera");

        await using var otro = Contexto(_otro.Id, _usuarioOtro);
        (await LeerFechasBloqueadasAsync(otro, _formacion)).Should().BeEmpty("el Tenant del contexto no tiene acceso al contrato");
        (await LeerCertificadoBloqueadoAsync(otro, _aptitudMarcada, _referenciaAptitud)).Should().BeEmpty();
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty("la función de bloqueo no escribe una traza");

        var listados = await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(_contrato.Id);
        listados.Select(d => d.DocumentoId).Should().Contain(_formacion).And.NotContain(_informeSinMarca);
        (await new LectorDocumentosInboundEnBase(otro).DocumentosAutorizadosAsync(_contrato.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task La_revocacion_documental_durante_la_espera_libera_el_bloqueo_antes_de_cerrar_la_transaccion()
    {
        await using var lector = Contexto(_lector.Id, _usuarioLector);
        await using var transaccionLectora = await lector.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => LeerFechasBloqueadasAsync(lector, _formacion, _referenciaOriginal),
            async _ =>
            {
                await using var propietario = Contexto(_contratista.Id, _usuarioContratista);
                var consentimiento = await propietario.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
                consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
                await propietario.SaveChangesAsync();
            });

        resultado.Should().BeEmpty("el consentimiento se revocó mientras la sentencia esperaba el Documento");
        await ComprobarQueElDocumentoNoSigueBloqueadoAsync();
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_cambio_de_dia_durante_la_espera_deniega_y_libera_el_bloqueo_bajo_runtime()
    {
        var ultimoDiaVigente = _hoy.AddDays(2);
        await using (var contexto = Contexto(_lector.Id))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id);
            contrato.Actualizar(ultimoDiaVigente, CambioNotasContrato.Conservar, _usuarioLector, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        // El clon de este test sustituye la conversión a día local y conserva el reloj de la función desplegada.
        await using var preparar = new NpgsqlCommand(
            """
            CREATE TABLE public.prueba_medianoche (dia date NOT NULL, medianoche timestamptz NOT NULL);
            INSERT INTO public.prueba_medianoche VALUES (@dia, 'infinity');
            CREATE FUNCTION public.prueba_dia_negocio(p_instante timestamptz) RETURNS date
                LANGUAGE sql VOLATILE SET search_path TO 'pg_catalog', 'pg_temp' AS $$
                SELECT CASE WHEN p_instante < medianoche THEN dia ELSE dia + 1 END
                FROM public.prueba_medianoche;
            $$;
            REVOKE ALL ON FUNCTION public.prueba_dia_negocio(timestamptz) FROM PUBLIC;
            """, propietario);
        preparar.Parameters.AddWithValue("dia", ultimoDiaVigente);
        await preparar.ExecuteNonQueryAsync();

        await using var obtenerDefinicion = new NpgsqlCommand(
            "SELECT pg_catalog.pg_get_functiondef('public.app_inbound_bloquear_fechas_documento(uuid,uuid,text)'::regprocedure)", propietario);
        var definicion = (string)(await obtenerDefinicion.ExecuteScalarAsync())!;
        var definicionConMedianoche = Regex.Replace(definicion,
            @"\((pg_catalog\.\w+\(\)) AT TIME ZONE 'Europe/Madrid'\)::date", "public.prueba_dia_negocio($1)");
        definicionConMedianoche.Should().NotBe(definicion, "la prueba debe interceptar la conversión a día local");
        await using var instalar = new NpgsqlCommand(definicionConMedianoche, propietario);
        await instalar.ExecuteNonQueryAsync();

        await using var lector = Contexto(_lector.Id, _usuarioLector);
        await using var transaccionLectora = await lector.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => LeerFechasBloqueadasAsync(lector, _formacion, _referenciaOriginal),
            async _ =>
            {
                // La medianoche simulada queda entre el inicio de la espera observada y la liberación de la fila.
                await using var avanzarDia = new NpgsqlCommand(
                    "UPDATE public.prueba_medianoche SET medianoche = pg_catalog.clock_timestamp()", propietario);
                await avanzarDia.ExecuteNonQueryAsync();
            });

        resultado.Should().BeEmpty("el Contrato de Acceso dejó de estar vigente durante la espera");
        await ComprobarQueElDocumentoNoSigueBloqueadoAsync();
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task El_bloqueo_SQL_responde_25000_fuera_de_READ_COMMITTED_bajo_runtime(System.Data.IsolationLevel aislamiento)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);

        var bloquear = () => LeerFechasBloqueadasAsync(contexto, _formacion, _referenciaOriginal);

        (await bloquear.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000");
    }

    [Fact]
    public async Task El_Up_Down_Up_del_bloqueo_restaura_solo_su_funcion_y_sus_privilegios()
    {
        var migracion = new BloqueaFechasDeDocumentoOriginalInbound();
        const string bloqueo = "public.app_inbound_bloquear_fechas_documento(uuid,uuid,text)";
        const string listado = "public.app_inbound_documentos_autorizados(uuid)";
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        // El clon trae el Up aplicado. Deshacerlo prepara el punto de partida para Up, Down y Up.
        var firmaBloqueo = await FuncionAsync(bloqueo);
        var firmaListado = await FuncionAsync(listado);
        firmaBloqueo.Should().NotBeNull();
        firmaListado.Should().NotBeNull();
        await AplicarAsync(migracion.DownOperations);

        await AplicarAsync(migracion.UpOperations);
        (await FuncionAsync(bloqueo)).Should().Be(firmaBloqueo);
        (await FuncionAsync(listado)).Should().Be(firmaListado);
        await AplicarAsync(migracion.DownOperations);
        (await FuncionAsync(bloqueo)).Should().BeNull();
        (await FuncionAsync(listado)).Should().Be(firmaListado);
        await AplicarAsync(migracion.UpOperations);
        (await FuncionAsync(bloqueo)).Should().Be(firmaBloqueo);
        (await FuncionAsync(listado)).Should().Be(firmaListado);
        await transaccion.RollbackAsync();

        async Task AplicarAsync(IReadOnlyList<MigrationOperation> operaciones)
        {
            foreach (var operacion in operaciones.Cast<SqlOperation>())
            {
                await using var comando = new NpgsqlCommand(operacion.Sql, conexion, transaccion);
                await comando.ExecuteNonQueryAsync();
            }
        }

        async Task<string?> FuncionAsync(string firma)
        {
            await using var comando = new NpgsqlCommand(
                """
                SELECT concat(pg_get_functiondef(oid), E'\n', pg_get_userbyid(proowner), E'\n', proacl::text)
                FROM pg_proc WHERE oid = to_regprocedure(@firma)
                """, conexion, transaccion);
            comando.Parameters.AddWithValue("firma", firma);
            return (string?)await comando.ExecuteScalarAsync();
        }
    }

    // Una evidencia solo nace de un original que el contrato deja leer: las pruebas de volumen
    // crean originales reales de Ana, del mismo tipo que la formación autorizada.
    private async Task<Guid[]> CrearOriginalesLegiblesAsync(int cantidad)
    {
        await using var y = Contexto(_contratista.Id);
        var tipo = await y.Documentos.Where(d => d.Id == _formacion).Select(d => d.TipoDocumentoId).SingleAsync();
        var originales = Enumerable.Range(0, cantidad).Select(_ => Documento.DeTrabajador(_ana, tipo, _hoy.AddMonths(-2),
            VigenciaDocumento.VenceEl(_hoy.AddYears(1)), $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf")).ToArray();
        y.Documentos.AddRange(originales);
        await y.SaveChangesAsync();
        return originales.Select(d => d.Id).ToArray();
    }

    private async Task ComprobarQueElDocumentoNoSigueBloqueadoAsync()
    {
        // La transacción lectora sigue abierta. NOWAIT falla con 55P03 si la denegación retuvo el bloqueo.
        await using var otraConexion = Contexto(_contratista.Id, _usuarioContratista);
        var filas = await otraConexion.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."Documentos" WHERE "Id" = {_formacion} FOR UPDATE NOWAIT
            """).ToListAsync();
        filas.Should().Equal(_formacion);
    }

    private Task<List<FechasDocumentoOriginalBloqueado>> LeerFechasBloqueadasAsync(
        CaeManagerDbContext contexto, Guid documentoId, string? referencia = null)
    {
        var archivo = new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)referencia ?? DBNull.Value };
        return contexto.Database.SqlQuery<FechasDocumentoOriginalBloqueado>(
            $"SELECT * FROM public.app_inbound_bloquear_fechas_documento({_contrato.Id}, {documentoId}, {archivo})").ToListAsync();
    }

    private Task<List<FechasDocumentoOriginalBloqueado>> LeerCertificadoBloqueadoAsync(
        CaeManagerDbContext contexto, Guid documentoId, string? referencia = null)
    {
        var archivo = new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)referencia ?? DBNull.Value };
        return contexto.Database.SqlQuery<FechasDocumentoOriginalBloqueado>(
            $"SELECT * FROM public.app_inbound_bloquear_certificado_aptitud({_contrato.Id}, {documentoId}, {archivo})").ToListAsync();
    }

    [Fact]
    public async Task Las_evidencias_de_un_Tenant_no_las_ve_otro()
    {
        var evidencia = await RegistrarAsync(_formacion, _tipoFormacionX);

        await using (var contexto = Contexto(_otro.Id, _usuarioOtro))
        {
            (await contexto.EvidenciasInbound.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            (await contexto.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM \"EvidenciasInbound\"").SingleAsync())
                .Should().Be(0);
        }

        await using (var contexto = Contexto(_contratista.Id, _usuarioContratista))
            (await contexto.EvidenciasInbound.IgnoreQueryFilters().AnyAsync(e => e.Id == evidencia))
                .Should().BeFalse("tampoco el Tenant de la Empresa contratista ve la copia de su original");

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
            (await contexto.EvidenciasInbound.IgnoreQueryFilters().CountAsync()).Should().Be(1, "control: su Tenant propietario sí");
    }

    [Fact]
    public async Task El_CHECK_medico_admite_la_copia_entera_o_ninguna_y_siempre_exige_la_conclusion()
    {
        // La médica se inserta sin el lector: este test mira el CHECK, no la lectura entre Tenants.
        var medica = await InsertarMedicaAsync(ConclusionAptitud.Apto);
        var noMedica = await RegistrarAsync(_formacion, _tipoFormacionX);

        await RevocarSinEleccionAsync();
        await MigrarEscrituraAsync(abrir: false);
        // Durante el relevo, el disparador de 04 se adelanta al CHECK. Comprobamos ambas
        // protecciones sobre la misma evidencia aceptada, antes y después de abrir la escritura.
        var quitarConclusion = $"UPDATE \"EvidenciasInbound\" SET \"ConclusionAptitud\" = NULL WHERE \"Id\" = '{medica}'";
        var freno = await EjecutarComoPropietarioAsync(quitarConclusion);
        freno.Should().NotBeNull();
        (freno!.SqlState, freno.ConstraintName).Should().Be(
            (PostgresErrorCodes.CheckViolation, "TR_EvidenciasInbound_04"));
        await MigrarEscrituraAsync(abrir: true);

        foreach (var (sentencia, motivo) in new[]
                 {
                     ($"UPDATE \"EvidenciasInbound\" SET \"HuellaSha256\" = NULL WHERE \"Id\" = '{medica}'",
                         "un certificado con archivo y sin huella"),
                     ($"UPDATE \"EvidenciasInbound\" SET \"ArchivoUrl\" = NULL WHERE \"Id\" = '{medica}'",
                         "un certificado con huella y sin archivo"),
                     (quitarConclusion, "un certificado aceptado sin conclusión"),
                     ($"UPDATE \"EvidenciasInbound\" SET \"ConclusionAptitud\" = 'Apto' WHERE \"Id\" = '{noMedica}'",
                         "una evidencia con archivo y conclusión"),
                     ($"UPDATE \"EvidenciasInbound\" SET \"ArchivoUrl\" = NULL, \"HuellaSha256\" = NULL WHERE \"Id\" = '{noMedica}'",
                         "una evidencia sin archivo ni conclusión"),
                 })
        {
            var error = await EjecutarComoPropietarioAsync(sentencia);
            error.Should().NotBeNull(motivo);
            (error!.SqlState, error.ConstraintName).Should().Be(
                (PostgresErrorCodes.CheckViolation, "CK_EvidenciasInbound_ArchivoSegunConclusion"), motivo);
        }

        (await EjecutarComoPropietarioAsync(
                $"UPDATE \"EvidenciasInbound\" SET \"ConclusionAptitud\" = 'NoApto' WHERE \"Id\" = '{medica}'"))
            .Should().BeNull("control: la misma identidad sí cambia lo que el CHECK admite");
        (await EjecutarComoPropietarioAsync(
                $"UPDATE \"EvidenciasInbound\" SET \"ArchivoUrl\" = NULL, \"HuellaSha256\" = NULL WHERE \"Id\" = '{medica}'"))
            .Should().BeNull("las registradas antes de conservar la copia siguen siendo válidas");
    }

    [Fact]
    public async Task La_disponibilidad_sigue_al_disparador_y_un_cierre_con_la_ficha_abierta_devuelve_un_error()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await CambiarCierreDeEscrituraAsync(abrir: false);
        IDisponibilidadDevolucionCertificado disponibilidad = contexto;
        (await disponibilidad.EstaAbiertaAsync(default)).Should().BeFalse();
        await CambiarCierreDeEscrituraAsync(abrir: true);
        (await disponibilidad.EstaAbiertaAsync(default)).Should().BeTrue();
        await CambiarCierreDeEscrituraAsync(abrir: false);

        var comando = new RegistrarEvidenciaInboundCommand(
            _contrato.Id, _aptitudMarcada, _tipoAptitudX, null, Vistas(_aptitudMarcada),
            HuellaVista: HuellaAptitud, Devolucion: new(MotivoDevolucionCertificado.AmbasFechas, true))
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _aptitudMarcada, HuellaAptitud) };
        var registro = CrearRegistro(contexto, contexto);
        var cerrada = await registro.Handle(comando, default);
        cerrada.Error.Should().Be(EvidenciaInboundErrores.DevolucionCerrada);
        (await disponibilidad.EstaAbiertaAsync(default)).Should().BeFalse();
        contexto.ChangeTracker.HasChanges().Should().BeFalse();
        (await contexto.EvidenciasInbound.AnyAsync()).Should().BeFalse();

        await CambiarCierreDeEscrituraAsync(abrir: true);
        (await disponibilidad.EstaAbiertaAsync(default)).Should().BeTrue();
        (await registro.Handle(comando, default)).EsExitoso.Should().BeTrue();
        (await contexto.EvidenciasInbound.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task El_CHECK_solo_admite_sin_conclusion_un_certificado_devuelto()
    {
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var resultado = await CrearRegistro(contexto, contexto).Handle(
                new(_contrato.Id, _aptitudMarcada, _tipoAptitudX, null, Vistas(_aptitudMarcada),
                    HuellaVista: Convert.ToHexString(SHA256.HashData(ContenidoAptitud)).ToLowerInvariant(),
                    Devolucion: new(MotivoDevolucionCertificado.AmbasFechas, true))
                { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _aptitudMarcada, HuellaAptitud) }, CancellationToken.None);
            resultado.EsExitoso.Should().BeTrue(resultado.EsExitoso ? null : resultado.Error.Codigo);
        }

        Guid devuelta;
        await using (var lectura = Contexto(_lector.Id, _usuarioLector))
        {
            var fila = await lectura.EvidenciasInbound.SingleAsync();
            devuelta = fila.Id;
            (fila.Estado, fila.EsCertificadoDevuelto, fila.ArchivoUrl).Should().Be((EstadoEvidenciaInbound.Rechazada, true, (string?)null));
        }

        foreach (var (cambio, motivo) in new[]
                 {
                     ("\"Estado\" = 'Aceptada'", "aceptada sin conclusión"),
                     ("\"ArchivoUrl\" = 'a.pdf', \"HuellaSha256\" = repeat('a', 64)", "devuelta con copia"),
                 })
        {
            var error = await EjecutarComoPropietarioAsync($"UPDATE \"EvidenciasInbound\" SET {cambio} WHERE \"Id\" = '{devuelta}'");
            error.Should().NotBeNull(motivo);
            (error!.SqlState, error.ConstraintName).Should().Be(
                (PostgresErrorCodes.CheckViolation, "CK_EvidenciasInbound_ArchivoSegunConclusion"), motivo);
        }
    }

    [Fact]
    public async Task Durante_el_relevo_la_version_anterior_sigue_registrando_el_certificado_sin_copia()
    {
        // El INSERT de la versión desplegada: bajo runtime, con la conclusión y sin archivo ni huella.
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var plantilla = EvidenciaInbound.Registrar(
                new(_contrato.Id, _contratista.Id, _aptitudMarcada, _autorizacion), _tipoAptitudX,
                new(_ana, "Ana Pérez", "12345678Z"), Vistas(_aptitudMarcada).Emision, Vistas(_aptitudMarcada).Vencimiento,
                true, ConclusionAptitud.Apto, new("no-se-guarda.pdf", new string('c', 64)), _usuarioLector, DateTime.UtcNow);
            var fila = contexto.EvidenciasInbound.Add(plantilla);
            fila.Property(e => e.ArchivoUrl).CurrentValue = null;
            fila.Property(e => e.HuellaSha256).CurrentValue = null;
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_lector.Id, _usuarioLector);
        var dto = (await new ObtenerEvidenciasInboundQueryHandler(lectura, lectura, lectura, Alcance(), Usuario(), new AutorizacionInboundQuePermite())
            .Handle(new(_contrato.Id), CancellationToken.None))!.Should().ContainSingle().Subject;
        (dto.SoloConclusionAptitud, dto.ConclusionAptitud, dto.TieneArchivo, dto.HuellaSha256)
            .Should().Be((true, ConclusionAptitud.Apto, false, (string?)null));
    }

    public enum AltaDelTipo { Siembra, Usuario, SinAuditoria, SiembraRenombrada, SiembraSinHuella, SiembraArchivada, ReconocimientoMedico, Integracion, SiembraConOtroNombre }

    [Theory]
    [InlineData(AltaDelTipo.Siembra, true)]
    [InlineData(AltaDelTipo.Usuario, false)]
    [InlineData(AltaDelTipo.SinAuditoria, false)]
    [InlineData(AltaDelTipo.SiembraRenombrada, false)]
    [InlineData(AltaDelTipo.SiembraSinHuella, false)]
    [InlineData(AltaDelTipo.SiembraArchivada, false)]
    [InlineData(AltaDelTipo.ReconocimientoMedico, false)]
    [InlineData(AltaDelTipo.Integracion, false)]
    [InlineData(AltaDelTipo.SiembraConOtroNombre, false)]
    public async Task La_migracion_marca_solo_el_certificado_sembrado(AltaDelTipo alta, bool marcado)
    {
        var tipo = new TipoDocumento(
            alta is AltaDelTipo.ReconocimientoMedico or AltaDelTipo.SiembraConOtroNombre ? "Reconocimiento médico" : TipoDocumento.NombreCertificadoAptitud,
            12, true, 1, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        if (alta != AltaDelTipo.SiembraSinHuella)
        {
            // La huella que 20261022180000 dio también a un tipo creado a mano con ese nombre.
            tipo.EstablecerGrupo(GrupoTipoDocumento.VigilanciaDeLaSalud);
            tipo.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
        }
        if (alta == AltaDelTipo.SiembraArchivada)
            tipo.Archivar(null);

        using (alta == AltaDelTipo.Integracion ? AmbitoActorAuditoria.EstablecerIntegracionExterna() : null)
        await using (var contexto = alta == AltaDelTipo.Usuario
                         ? Contexto(_otro.Id, _usuarioOtro, Roles.Administrador, conAuditoria: true)
                         : Contexto(_otro.Id, conAuditoria: alta != AltaDelTipo.SinAuditoria))
        {
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            if (alta == AltaDelTipo.SiembraRenombrada)
                foreach (var nombre in new[] { "Informe médico", TipoDocumento.NombreCertificadoAptitud })
                {
                    tipo.Actualizar(nombre, 12, true, 1, tipo.Requerido, tipo.Naturaleza, null, null, null, null, null);
                    await contexto.SaveChangesAsync();
                }
            (await contexto.RegistrosAuditoria.CountAsync(r => r.EntidadId == tipo.Id && r.Accion == "Creado"))
                .Should().Be(alta == AltaDelTipo.SinAuditoria ? 0 : 1, "control: la fila del alta la escribe el interceptor real");
            (await contexto.RegistrosAuditoria.AnyAsync(r => r.EntidadId == tipo.Id
                    && r.TipoActor == CaeManager.Domain.Auditoria.TipoActorAuditoria.IntegracionExterna))
                .Should().Be(alta == AltaDelTipo.Integracion, "control: el alta de una integración consta como suya");
        }

        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        async Task<bool> MarcadoAsync(Guid id) =>
            (bool)(await EscalarAsync(propietario, $"SELECT \"SoloConclusionAptitud\" FROM public.\"TiposDocumento\" WHERE \"Id\" = '{id}'"))!;

        // Renombrado fuera de la aplicación: no deja fila «Modificado», y la del alta dice otro nombre.
        if (alta == AltaDelTipo.SiembraConOtroNombre)
            (await EjecutarAsync(propietario, $"UPDATE public.\"TiposDocumento\" SET \"Nombre\" = '{TipoDocumento.NombreCertificadoAptitud}' WHERE \"Id\" = '{tipo.Id}'"))
                .Should().Be(1);

        var migracion = new CopiaCertificadoAptitudInbound();
        var marca = migracion.UpOperations.OfType<SqlOperation>().Single(o => o.Sql.Contains("SET \"SoloConclusionAptitud\" = true")).Sql;
        var desmarca = migracion.DownOperations.OfType<SqlOperation>().Single(o => o.Sql.Contains("SET \"SoloConclusionAptitud\" = false")).Sql;
        await EjecutarAsync(propietario, marca);
        await EjecutarAsync(propietario, marca);
        (await MarcadoAsync(tipo.Id)).Should().Be(marcado);

        await EjecutarAsync(propietario, desmarca);
        (await MarcadoAsync(tipo.Id)).Should().BeFalse("al deshacer, las renuncias no pueden quedar legibles");
    }

    [Theory]
    [InlineData("Certificado de aptitud médica", true)]
    [InlineData("Informe médico", false)]
    public async Task La_migracion_no_marca_el_tipo_inicial_si_su_Tenant_lo_renombro(string nombre, bool marcado)
    {
        var operaciones = new CopiaCertificadoAptitudInbound().UpOperations.ToList();
        var desmarcar = operaciones.OfType<SqlOperation>()
            .Single(o => o.Sql.Contains("\"Nombre\" <> 'Certificado de aptitud médica'", StringComparison.Ordinal));
        operaciones.IndexOf(desmarcar).Should().BeGreaterThan(operaciones.FindIndex(o => o is UpdateDataOperation),
            "la marca por Id va antes: al revés, un tipo renombrado quedaría legible");
        operaciones.Should().Contain(o => o is UpdateDataOperation, "control: hay una marca por Id");
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var transaccion = await propietario.BeginTransactionAsync();
        const string inicial = "\"Id\" = '10000000-0000-0000-0000-000000000001'";

        (await EjecutarAsync(propietario,
            $"UPDATE public.\"TiposDocumento\" SET \"Nombre\" = '{nombre}', \"SoloConclusionAptitud\" = true WHERE {inicial}"))
            .Should().Be(1, "control: el tipo inicial existe");
        await EjecutarAsync(propietario, desmarcar.Sql);

        (await EscalarAsync(propietario, $"SELECT \"SoloConclusionAptitud\" FROM public.\"TiposDocumento\" WHERE {inicial}"))
            .Should().Be(marcado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_migracion_no_marca_el_tipo_inicial_que_recupero_su_nombre_o_esta_archivado(bool archivado)
    {
        var inicial = new Guid("10000000-0000-0000-0000-000000000001");
        await using (var contexto = Contexto(new Guid("00000000-0000-0000-0000-000000000001"), conAuditoria: true))
        {
            var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == inicial);
            if (archivado)
                tipo.Archivar(null);
            else
                foreach (var nombre in new[] { "Informe médico", TipoDocumento.NombreCertificadoAptitud })
                {
                    tipo.Actualizar(nombre, 12, true, 1, tipo.Requerido, tipo.Naturaleza, null, null, null, null, null);
                    await contexto.SaveChangesAsync();
                }
            await contexto.SaveChangesAsync();
            tipo.Nombre.Should().Be(TipoDocumento.NombreCertificadoAptitud, "control: hoy se llama como el certificado");
        }
        var desmarcar = new CopiaCertificadoAptitudInbound().UpOperations.OfType<SqlOperation>()
            .Single(o => o.Sql.Contains("\"Nombre\" <> 'Certificado de aptitud médica'", StringComparison.Ordinal)).Sql;
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await EjecutarAsync(propietario, $"UPDATE public.\"TiposDocumento\" SET \"SoloConclusionAptitud\" = true WHERE \"Id\" = '{inicial}'");
        await EjecutarAsync(propietario, desmarcar);

        (await EscalarAsync(propietario, $"SELECT \"SoloConclusionAptitud\" FROM public.\"TiposDocumento\" WHERE \"Id\" = '{inicial}'"))
            .Should().Be(false, "entretanto se ha podido archivar en él un informe");
    }

    [Fact]
    public async Task Deshacer_la_migracion_se_detiene_si_hay_copias_y_restaura_la_funcion_de_lectura()
    {
        await InsertarMedicaAsync(ConclusionAptitud.Apto);
        var migracion = new CopiaCertificadoAptitudInbound();
        migracion.DownOperations[0].Should().BeOfType<SqlOperation>().Which.Sql.Should().Be(
            migracion.UpOperations[0].Should().BeOfType<SqlOperation>().Subject.Sql, "las dos empiezan por comprobar el propietario").And.Contain("pg_roles");
        var guarda = migracion.DownOperations[1]
            .Should().BeOfType<SqlOperation>().Subject.Sql;
        const string funcion = "app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)";
        string Reescrituras(IEnumerable<MigrationOperation> operaciones) => string.Join("\n",
            operaciones.OfType<SqlOperation>().Where(o => o.Sql.Contains($"'public.{funcion}'", StringComparison.Ordinal)).Select(o => o.Sql));
        const string definicion = $"SELECT pg_get_functiondef('public.{funcion}'::regprocedure)";

        (await EjecutarComoPropietarioAsync(guarda))!.MessageText.Should().Contain("hay evidencias de aptitud con copia");

        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var transaccion = await propietario.BeginTransactionAsync();
        await EjecutarAsync(propietario, "UPDATE \"EvidenciasInbound\" SET \"ArchivoUrl\" = NULL, \"HuellaSha256\" = NULL WHERE \"SoloConclusionAptitud\"");
        await EjecutarAsync(propietario, guarda);

        var conExclusion = (string)(await EscalarAsync(propietario, definicion))!;
        conExclusion.Should().Contain("AND NOT d.\"EsRenuncia\"");
        await EjecutarAsync(propietario, Reescrituras(migracion.DownOperations));
        (await EscalarAsync(propietario, definicion)).Should().Be(
            conExclusion.Replace(" AND NOT d.\"EsRenuncia\"", "", StringComparison.Ordinal)
                .Replace("(td.\"SoloConclusionAptitud\" AND td.\"Nombre\" = 'Certificado de aptitud médica')", "td.\"SoloConclusionAptitud\"",
                    StringComparison.Ordinal));
        await EjecutarAsync(propietario, Reescrituras(migracion.UpOperations));
        (await EscalarAsync(propietario, definicion)).Should().Be(conExclusion);
    }

    private static async Task<int> EjecutarAsync(NpgsqlConnection conexion, string sentencia)
    {
        await using var orden = new NpgsqlCommand(sentencia, conexion);
        return await orden.ExecuteNonQueryAsync();
    }

    private static async Task<object?> EscalarAsync(NpgsqlConnection conexion, string sentencia)
    {
        await using var orden = new NpgsqlCommand(sentencia, conexion);
        return await orden.ExecuteScalarAsync();
    }

    [Fact]
    public async Task Una_evidencia_con_archivo_no_puede_ser_de_un_tipo_marcado_del_catalogo_propio()
    {
        var noMedica = await RegistrarAsync(_formacion, _tipoFormacionX);

        var error = await EjecutarComoPropietarioAsync(
            $"UPDATE \"EvidenciasInbound\" SET \"TipoDocumentoId\" = '{_tipoAptitudX}' WHERE \"Id\" = '{noMedica}'");

        error.Should().NotBeNull();
        error!.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.MessageText.Should().Contain("solo conclusión de aptitud");
    }

    [Fact]
    public async Task Rechazar_y_validar_funcionan_bajo_runtime_con_los_privilegios_por_columna()
    {
        var evidencia = await RegistrarAsync(_formacion, _tipoFormacionX);
        var vista = await LeerEvidenciaAsync(evidencia);
        var rechazo = new RechazarEvidenciaInboundCommand(evidencia, CausaRechazoEvidenciaInbound.DatosErroneos,
            "El nombre no coincide", vista.Version);

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            (await CrearRechazo(contexto).Handle(rechazo, CancellationToken.None)).EsExitoso.Should().BeTrue();
        }

        Guid versionRechazada;
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var guardada = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == evidencia);
            versionRechazada = guardada.Version;
            versionRechazada.Should().NotBe(vista.Version);
            (guardada.Estado, guardada.CausaRechazo, guardada.MotivoRechazo, guardada.RechazadaPorUsuarioId)
                .Should().Be((EstadoEvidenciaInbound.Rechazada, CausaRechazoEvidenciaInbound.DatosErroneos, "El nombre no coincide", _usuarioLector));
            (await new ValidarEvidenciaInboundCommandHandler(new EvidenciaInboundRepository(contexto), contexto, Alcance(), Usuario(), contexto, TimeProvider.System, new AutorizacionInboundQuePermite(),
                    SerializarFechas(contexto), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)))
                    .Handle(new(evidencia, Vistas(_formacion), versionRechazada) { IdentidadVista = new("12345678Z") }, CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var actual = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == evidencia);
            actual.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
            actual.Version.Should().NotBe(versionRechazada).And.NotBe(vista.Version);
            (await CrearRechazo(contexto).Handle(rechazo, CancellationToken.None)).Error.Codigo.Should()
                .Be(ConcurrenciaOptimista.CodigoConflicto);
        }
    }

    // AF-05b (ronda 2 del revisor-puente, hallazgo 1): el DbContext de la portería es el del circuito y vive mucho. El evaluador
    // de aptitud (el de «Aptos hoy» y ComprobarCredencial) lee sin seguimiento: no deja entidades rastreadas y un rechazo hecho
    // desde otra sesión se ve en la evaluación siguiente con el mismo contexto.
    [Fact]
    public async Task El_evaluador_de_aptitud_no_rastrea_nada_y_ve_un_rechazo_hecho_desde_otra_sesion_con_el_mismo_contexto()
    {
        var evidencia = await RegistrarAsync(_formacion, _tipoFormacionX);
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
            var formacion = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
            var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
            plantilla.AnadirRequisito(formacion, requisitoBase: null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            contexto.PlantillasRequisitos.Add(plantilla);
            await contexto.SaveChangesAsync();
        }

        await using var porteria = Contexto(_lector.Id, _usuarioLector);
        var evaluador = new EvaluadorAptitudInbound(porteria, porteria, porteria, porteria, Alcance());
        var antes = await evaluador.EvaluarAsync(
            _contrato.CentroId, null, CancellationToken.None, AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria);
        antes.Trabajadores.Should().ContainSingle(t => t.Dto.Estado == EstadoAptitudInbound.Apto,
            "control: la evidencia Aceptada cumple el requisito del Centro");
        porteria.ChangeTracker.Entries().Should().BeEmpty("el evaluador lee contratos, evidencias y tipos sin seguimiento");

        // Control del instrumento: la misma lectura con seguimiento sí deja la evidencia rastreada en otro contexto.
        await using (var conSeguimiento = Contexto(_lector.Id, _usuarioLector))
        {
            await conSeguimiento.EvidenciasInbound.Where(e => e.Id == evidencia).ToListAsync();
            conSeguimiento.ChangeTracker.Entries().Should().NotBeEmpty("control: el ChangeTracker ve una lectura con seguimiento");
        }

        await using (var gestion = Contexto(_lector.Id, _usuarioLector))
        {
            var vista = await LeerEvidenciaAsync(evidencia);
            (await CrearRechazo(gestion).Handle(new(vista.Id, CausaRechazoEvidenciaInbound.DatosErroneos,
                    "El nombre no coincide", vista.Version), CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        var despues = await evaluador.EvaluarAsync(
            _contrato.CentroId, null, CancellationToken.None, AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria);
        despues.Trabajadores.Should().NotContain(t => t.Dto.Estado == EstadoAptitudInbound.Apto,
            "el rechazo hecho desde otra sesión se ve aunque el contexto de la portería ya hubiera leído la evidencia");
        porteria.ChangeTracker.Entries().Should().BeEmpty();
    }

    private async Task<(Guid Evidencia, Guid Portero, CredencialAcceso Credencial)> PrepararEntradaAutorizadaAsync(int? serieAnterior = null)
    {
        var evidencia = await RegistrarAsync(_formacion, _tipoFormacionX);
        var portero = Guid.NewGuid();
        var centro = _contrato.CentroId;
        var credencial = CredencialAcceso.Emitir(new(_contratista.Id, _ana, "Ana Pérez", "12345678Z"),
            _usuarioLector, DateTime.UtcNow, serieAnterior);
        await using (var contexto = Contexto(_lector.Id))
        {
            var rol = await contexto.Roles.Where(r => r.Name == Roles.ControlAcceso).Select(r => r.Id).SingleAsync();
            Cuenta(contexto, portero, _lector.Id, rol);
            contexto.CredencialesAcceso.Add(credencial);
            await contexto.SaveChangesAsync();
            contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(portero, centro));
            await PedidosDelCentroDePrueba.BorrarAsync(contexto, centro);
            var formacion = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
            var plantilla = PlantillaRequisitos.ParaCentro(centro);
            plantilla.AnadirRequisito(formacion, requisitoBase: null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            contexto.PlantillasRequisitos.Add(plantilla);
            await contexto.SaveChangesAsync();
        }

        return (evidencia, portero, credencial);
    }

    // El Centro pide además el certificado de aptitud, sin bloquear: sin pedirlo no se lee ni se registra.
    private async Task PedirCertificadoAsync()
    {
        await using var contexto = Contexto(_lector.Id);
        await PedidosDelCentroDePrueba.PedirAsync(contexto, _contrato.CentroId, PedidosDelCentroDePrueba.CertificadoAptitud);
    }

    [Theory]
    [InlineData("sin cambios")]
    [InlineData("retirada de la asignación")]
    [InlineData("baja durante la espera")]
    [InlineData("baja al guardar")]
    public async Task La_entrada_se_serializa_y_no_se_guarda_si_gana_la_retirada_o_la_baja_del_Centro(string cambio)
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        var centro = _contrato.CentroId;
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        var usuario = new CurrentUserServiceFalso(portero, Roles.ControlAcceso, tenantOrigenId: _lector.Id, papel: PapelActivo.TenantDeOrigen);
        var registrar = new RegistrarEntradaCommandHandler(
            new FirmanteQueAcepta(credencial, centro), new CredencialAccesoRepository(porteria),
            new UsuarioControlAccesoCentroRepository(porteria), porteria, porteria, porteria, porteria,
            Alcance(), usuario, new AutorizacionInbound(usuario), new RegistroAccesoRepository(porteria),
            new TransaccionDeComando(porteria), TimeProvider.System);

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await gestion.Database.BeginTransactionAsync();
        // Sin el cerrojo del Trabajador, la entrada llega hasta el guardado y espera a la vigencia del Centro.
        if (cambio != "baja al guardar")
            await new RegistroAccesoRepository(gestion).BloquearDelTrabajadorEnCentroAsync(
                _lector.Id, centro, _contratista.Id, _ana);
        if (cambio is "baja durante la espera" or "baja al guardar")
        {
            var entidad = await gestion.Centros.SingleAsync(c => c.Id == centro);
            entidad.MarcarComoEliminado(_usuarioLector);
            await new CentroRepository(gestion).GuardarBajasAsync([centro], ct => gestion.SaveChangesAsync(ct), default);
        }

        var pid = ((NpgsqlConnection)gestion.Database.GetDbConnection()).ProcessID;
        var pendiente = registrar.Handle(new("token", centro, Guid.NewGuid()), CancellationToken.None);
        Result<RegistroAccesoDto> entrada;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, pendiente,
                "la entrada tiene que esperar al Trabajador o a la baja del Centro antes de insertar");
            if (cambio == "retirada de la asignación")
            {
                var asignaciones = new UsuarioControlAccesoCentroRepository(gestion);
                await asignaciones.BloquearDeUsuarioAsync(_lector.Id, portero);
                asignaciones.Retirar((await asignaciones.ObtenerDeUsuarioAsync(portero)).Single());
                await gestion.SaveChangesAsync();
            }
        }
        finally
        {
            await transaccion.CommitAsync();
            entrada = await pendiente;
        }

        if (cambio == "sin cambios")
            entrada.EsExitoso.Should().BeTrue();
        else
            entrada.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        await using var control = Contexto(_lector.Id);
        (await control.RegistrosAcceso.CountAsync()).Should().Be(cambio == "sin cambios" ? 1 : 0);
    }

    // Decisión del 2026-12-26, con la lectura de asignaciones de verdad: en la portería, la lista y el recuento basta con estar en
    // regla en uno de los contratos del Centro con asignación confirmada; lo de un contrato suspendido no acredita otro.
    [Fact]
    public async Task La_entrada_la_lista_y_el_recuento_se_dan_por_el_contrato_en_regla_del_Centro()
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        var segundo = ContratoAcceso.Crear(_cliente, _contrato.CentroId, _contrato.EmpresaContratistaId, _hoy.AddDays(-5), null, null);
        segundo.VincularTenantContratista(_contratista.Id);
        await using (var alta = Contexto(_lector.Id, _usuarioLector))
        {
            alta.ContratosAcceso.Add(segundo);
            await alta.SaveChangesAsync();
        }
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, segundo.Id, _contrato.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await origen.SaveChangesAsync();
        }

        await ComprobarAsync(EstadoAptitudInbound.Apto, "la asignación al segundo contrato está sin confirmar");
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
        await ComprobarAsync(EstadoAptitudInbound.Apto, "en el segundo falta lo que pide el Centro, pero basta con el primero");
        await using (var gestion = Contexto(_lector.Id, _usuarioLector))
        {
            (await gestion.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id)).Suspender();
            await gestion.SaveChangesAsync();
        }
        await ComprobarAsync(null, "el que estaba en regla está suspendido y en el segundo no hay nada");

        async Task ComprobarAsync(EstadoAptitudInbound? esperado, string porQue)
        {
            var autorizado = esperado == EstadoAptitudInbound.Apto;
            await using var gestion = Contexto(_lector.Id, _usuarioLector);
            var filas = await new ObtenerAptosHoyDelCentroQueryHandler(gestion, gestion, gestion, gestion, Alcance(),
                new AutorizacionInboundQuePermite()).Handle(new(_contrato.CentroId), default);
            filas.Select(f => (f.TrabajadorId, f.Estado)).Should().Equal(esperado is { } estado ? [(_ana, estado)] : [], porQue);

            var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
            using var servicios = new ServiceCollection()
                .AddSingleton<MediatR.IRequestHandler<LineaInboundVigenteQuery, bool>>(
                    new LineaInboundVigenteQueryHandler(gestion, tenant, TimeProvider.System))
                .BuildServiceProvider();
            (await new ContarAutorizacionesHoyQueryHandler(gestion, gestion, gestion, gestion, Alcance(), new AutorizacionInboundQuePermite(),
                new MediatR.Mediator(servicios), tenant, Usuario(), new InvalidadorAlcanceInerte()).Handle(new(), default))
                .Should().Be(autorizado ? 1 : 0, porQue);

            await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
            var entrada = await EntrarAsync(porteria, portero, credencial);
            entrada.EsExitoso.Should().Be(autorizado, porQue);
            if (!autorizado)
                return;

            // Cada comprobación parte de fuera del Centro de Trabajo. B037 impide dos entradas seguidas.
            (await EntrarAsync(porteria, portero, credencial)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
            var centro = _contrato.CentroId;
            var usuario = new CurrentUserServiceFalso(portero, Roles.ControlAcceso, tenantOrigenId: _lector.Id, papel: PapelActivo.TenantDeOrigen);
            var salir = new RegistrarSalidaCommandHandler(new FirmanteQueAcepta(credencial, centro),
                new CredencialAccesoRepository(porteria), new UsuarioControlAccesoCentroRepository(porteria),
                porteria, porteria, porteria, porteria, Alcance(), usuario, new AutorizacionInbound(usuario),
                new RegistroAccesoRepository(porteria), new TransaccionDeComando(porteria), TimeProvider.System);
            (await salir.Handle(new("token", centro, Guid.NewGuid(), entrada.Valor.RegistroId), default))
                .EsExitoso.Should().BeTrue(porQue);
        }
    }

    [Theory]
    [InlineData(false, 1, EstadoAptitudInbound.NoApto)]
    [InlineData(false, 13, EstadoAptitudInbound.Apto)]
    [InlineData(true, 1, EstadoAptitudInbound.Apto)]
    public async Task La_entrada_y_la_lista_leen_tambien_los_requisitos_y_las_equivalencias_retirados(
        bool equivalenciaRetirada, int meses, EstadoAptitudInbound esperado)
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        // El certificado se lee mientras el requisito o la equivalencia que lo piden siguen activos; se retiran después.
        await using (var contexto = Contexto(_lector.Id))
        {
            var aptitud = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoAptitudX);
            var plantilla = await contexto.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync(p => p.CentroId == _contrato.CentroId && p.Activa);
            if (equivalenciaRetirada)
            {
                var equivalencia = EquivalenciaDocumental.Crear(aptitud, plantilla.Requisitos.Single());
                contexto.EquivalenciasDocumentales.Add(equivalencia);
                await contexto.SaveChangesAsync();
                await InsertarMedicaAsync(ConclusionAptitud.NoApto, _ana, meses);
                equivalencia.Retirar();
            }
            else
            {
                var retirado = plantilla.AnadirRequisito(aptitud, requisitoBase: null, new AtributosRequisito(
                    OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos,
                    TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
                contexto.Add(retirado);
                await contexto.SaveChangesAsync();
                await InsertarMedicaAsync(ConclusionAptitud.NoApto, _ana, meses);
                plantilla.RetirarRequisito(retirado.Id);
            }
            await contexto.SaveChangesAsync();
        }

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        (await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance()).EvaluarAsync(_contrato.CentroId, null, default))
            .Trabajadores.Single(t => t.Dto.TrabajadorId == _ana).Dto.Estado.Should().Be(esperado);
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, credencial)).EsExitoso.Should().Be(esperado == EstadoAptitudInbound.Apto);
    }

    [Theory]
    [InlineData(1, EstadoAptitudInbound.Apto)]
    [InlineData(2, EstadoAptitudInbound.NoApto)]
    public async Task Un_Apto_posterior_levanta_el_No_apto_en_la_entrada_y_en_la_lista(int mesesDelApto, EstadoAptitudInbound esperado)
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        await PedirCertificadoAsync();
        await InsertarMedicaAsync(ConclusionAptitud.NoApto, _ana, 2);
        Documento nuevo;
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var tipo = await tec.Documentos.Where(d => d.Id == _aptitudMarcada).Select(d => d.TipoDocumentoId).SingleAsync();
            nuevo = Documento.DeTrabajador(_ana, tipo, _hoy.AddMonths(-mesesDelApto), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)),
                $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
            tec.Documentos.Add(nuevo);
            await tec.SaveChangesAsync();
        }
        await InsertarMedicaAsync(ConclusionAptitud.Apto, _ana, mesesDelApto, nuevo.Id, nuevo.FechaVencimiento);

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        (await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance()).EvaluarAsync(_contrato.CentroId, null, default))
            .Trabajadores.Single(t => t.Dto.TrabajadorId == _ana).Dto.Estado.Should().Be(esperado);
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, credencial)).EsExitoso.Should().Be(esperado == EstadoAptitudInbound.Apto);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_ficha_vigente_se_deniega_la_entrada_y_se_conserva_la_fila_no_apta(bool anonimizar)
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        await using var origen = Contexto(_contratista.Id, _usuarioContratista);
        var ana = await origen.Trabajadores.SingleAsync(t => t.Id == _ana);
        if (anonimizar)
            ana.Anonimizar(DateTime.UtcNow);
        else
            ana.MarcarComoEliminado(_usuarioContratista);
        await origen.SaveChangesAsync();

        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, credencial)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        var evaluador = new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance());
        var fila = (await evaluador.EvaluarAsync(_contrato.CentroId, null, default)).Trabajadores.Single(t => t.Dto.TrabajadorId == _ana);
        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Dto.Causa.Should().Be(CausaNoAptitudInbound.RequiereReemision);

        var repositorio = new CredencialAccesoRepository(gestion);
        var invalidador = new InvalidadorAlcanceInerte();
        var permiso = new AutorizacionInboundQuePermite();
        var panel = new ObtenerCredencialesContratoAccesoQueryHandler(gestion, gestion, gestion, gestion,
            repositorio, Alcance(), invalidador, TimeProvider.System, permiso);
        var persona = (await panel.Handle(new(_contrato.Id), default))!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        (persona.RequiereReemision, persona.PuedeRegenerar, persona.PuedeRevocar).Should().Be((true, false, true));
        (await RegenerarAsync(gestion, credencial, gestion)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        var revocar = new RevocarCredencialCommandHandler(repositorio, gestion, gestion, Alcance(), invalidador,
            Usuario(), gestion, gestion, TimeProvider.System, permiso);
        (await revocar.Handle(new(credencial.Id, MotivoRevocacionCredencial.Otro, credencial.Version), default)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corregir_el_DNI_permite_salir_pero_solo_se_vuelve_a_entrar_con_la_nueva_serie(bool revocar)
    {
        var (formacion, portero, anterior) = await PrepararEntradaAutorizadaAsync();
        await PedirCertificadoAsync();
        var centro = _contrato.CentroId;
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        var usuario = new CurrentUserServiceFalso(portero, Roles.ControlAcceso, tenantOrigenId: _lector.Id, papel: PapelActivo.TenantDeOrigen);
        var autorizacion = new AutorizacionInbound(usuario);
        var firmante = new FirmanteQueAcepta(anterior, centro);
        var credenciales = new CredencialAccesoRepository(porteria);
        var asignaciones = new UsuarioControlAccesoCentroRepository(porteria);
        var registros = new RegistroAccesoRepository(porteria);
        (await EntrarAsync(porteria, portero, anterior)).EsExitoso.Should().BeTrue();

        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            var ana = await origen.Trabajadores.SingleAsync(t => t.Id == _ana);
            ana.CorregirDocumentoIdentidad("87654321X");
            await origen.SaveChangesAsync();
        }

        var comprobar = new ComprobarCredencialQueryHandler(firmante, credenciales, asignaciones,
            porteria, porteria, porteria, porteria, porteria, Alcance(), usuario, autorizacion,
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(portero)),
            new RegistroAccesoDatoSensibleRepository(porteria, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance), registros,
            porteria, porteria);
        var denegada = (await comprobar.Handle(new("token", centro), default)).Valor;
        denegada.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        denegada.RequiereReemision.Should().BeTrue();
        denegada.DocumentoIdentidad.Should().Be("****678Z");

        var salir = new RegistrarSalidaCommandHandler(firmante, credenciales, asignaciones, porteria, porteria, porteria, porteria,
            Alcance(), usuario, autorizacion, registros, new TransaccionDeComando(porteria), TimeProvider.System);
        (await salir.Handle(new("token", centro, Guid.NewGuid(), denegada.EntradaAbiertaId!.Value), default)).EsExitoso.Should().BeTrue();
        (await EntrarAsync(porteria, portero, anterior)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);

        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        var evaluador = new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance());
        var lista = (await evaluador.EvaluarAsync(centro, null, default)).Trabajadores.Single(t => t.Dto.TrabajadorId == _ana);
        var individual = (await evaluador.EvaluarAsync(centro, _ana, default)).Trabajadores.Single();
        individual.Dto.Should().BeEquivalentTo(lista.Dto);
        individual.RequiereReemision.Should().BeTrue();
        lista.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        lista.Dto.Causa.Should().Be(CausaNoAptitudInbound.RequiereReemision);
        lista.RequiereReemision.Should().BeTrue();

        var gestorCae = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, _lector.Id, papel: PapelActivo.TenantDeOrigen);
        var permiso = new AutorizacionInbound(gestorCae);
        var repositorio = new CredencialAccesoRepository(gestion);
        var invalidador = new InvalidadorAlcanceInerte();
        var panel = new ObtenerCredencialesContratoAccesoQueryHandler(gestion, gestion, gestion, gestion,
            repositorio, Alcance(), invalidador, TimeProvider.System, permiso);
        async Task<TrabajadorCredencialDto> FilaAsync() =>
            (await panel.Handle(new(_contrato.Id), default))!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);

        var fila = await FilaAsync();
        fila.AccesoHoy.Should().Be(lista.Dto.Estado);
        (fila.RequiereReemision, fila.FaltaValidarDocumento, fila.PuedeRegenerar, fila.PuedeRevocar).Should().Be((true, true, false, true));
        (await RegenerarAsync(gestion, anterior, gestion)).Error.Should().Be(CredencialAccesoErrores.FaltaValidarDocumento);
        var emitir = new EmitirCredencialCommandHandler(repositorio, gestion, gestion, Alcance(), invalidador,
            gestorCae, gestion, gestion, TimeProvider.System, permiso);
        if (revocar)
        {
            var revocacion = new RevocarCredencialCommandHandler(repositorio, gestion, gestion, Alcance(), invalidador,
                gestorCae, gestion, gestion, TimeProvider.System, permiso);
            (await revocacion.Handle(new(anterior.Id, MotivoRevocacionCredencial.Otro, anterior.Version), default)).EsExitoso.Should().BeTrue();
            fila = await FilaAsync();
            (fila.PuedeEmitir, fila.FaltaValidarDocumento).Should().Be((false, true));
            (await emitir.Handle(new(_contratista.Id, _ana), default)).Error.Should().Be(CredencialAccesoErrores.FaltaValidarDocumento);
        }

        await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto, numeroVisto: "87654321X");
        // Revalidar después la formación con la identidad anterior no desplaza la evidencia coincidente.
        var antigua = await gestion.EvidenciasInbound.SingleAsync(e => e.Id == formacion);
        var ahora = DateTime.UtcNow;
        antigua.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _usuarioLector, ahora);
        await gestion.SaveChangesAsync();
        antigua.Validar(_usuarioLector, ahora.AddSeconds(1));
        await gestion.SaveChangesAsync();
        fila = await FilaAsync();
        (fila.FaltaValidarDocumento, fila.PuedeEmitir, fila.PuedeRegenerar).Should().Be((false, revocar, !revocar));
        fila.RequiereReemision.Should().Be(!revocar, "validar la evidencia no cambia la credencial emitida");
        if (revocar)
            (await emitir.Handle(new(_contratista.Id, _ana), default)).EsExitoso.Should().BeTrue();
        else
            (await RegenerarAsync(gestion, anterior, gestion)).Valor.Should().Be(2);

        var actual = await gestion.CredencialesAcceso.AsNoTracking().SingleAsync(c => c.Estado == EstadoCredencialAcceso.Emitida);
        (actual.SujetoDocumentoIdentidad, actual.Serie).Should().Be(("87654321X", 2));
        fila = await FilaAsync();
        (fila.RequiereReemision, fila.FaltaValidarDocumento, fila.PuedeRegenerar).Should().Be((false, false, true));
        fila.AccesoHoy.Should().Be(EstadoAptitudInbound.Apto);
        (await EntrarAsync(porteria, portero, anterior)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        (await EntrarAsync(porteria, portero, actual)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_porteria_no_registra_la_entrada_si_la_evidencia_se_rechazo_despues_de_comprobar(bool conNuevaSubida)
    {
        var (evidencia, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        await PedirCertificadoAsync();
        var centro = _contrato.CentroId;
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        var usuario = new CurrentUserServiceFalso(portero, Roles.ControlAcceso, tenantOrigenId: _lector.Id, papel: PapelActivo.TenantDeOrigen);
        var autorizacion = new AutorizacionInbound(usuario);
        var firmante = new FirmanteQueAcepta(credencial, centro);
        var credenciales = new CredencialAccesoRepository(porteria);
        var asignaciones = new UsuarioControlAccesoCentroRepository(porteria);
        var registros = new RegistroAccesoRepository(porteria);
        var comprobar = new ComprobarCredencialQueryHandler(firmante, credenciales, asignaciones,
            porteria, porteria, porteria, porteria, porteria, Alcance(), usuario, autorizacion,
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(portero)),
            new RegistroAccesoDatoSensibleRepository(porteria, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance), registros,
            porteria, porteria);
        var antes = await comprobar.Handle(new("token", centro), CancellationToken.None);
        antes.Valor.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);

        await using (var gestion = Contexto(_lector.Id, _usuarioLector))
        {
            var vista = await LeerEvidenciaAsync(evidencia);
            (await CrearRechazo(gestion).Handle(new(vista.Id, CausaRechazoEvidenciaInbound.DatosErroneos,
                    "El nombre no coincide", vista.Version), CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        if (conNuevaSubida)
        {
            await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto);
            await using var tce = Contexto(_lector.Id, _usuarioLector);
            var ahora = DateTime.UtcNow;
            tce.PendientesValidacionInbound.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()),
                _ana, _tipoFormacionX, ahora, ahora));
            await tce.SaveChangesAsync();
            var comprobacion = (await comprobar.Handle(new("token", centro), default)).Valor;
            comprobacion.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
            var pendiente = comprobacion.RequisitosPendientes.Should().ContainSingle().Which;
            pendiente.Estado.Should().Be(EstadoRequisitoPendiente.PendienteDeValidar);
            pendiente.ConsulteACoordinacion.Should().BeTrue();
        }

        var registrar = new RegistrarEntradaCommandHandler(firmante, credenciales, asignaciones,
            porteria, porteria, porteria, porteria, Alcance(), usuario, autorizacion, registros,
            new TransaccionDeComando(porteria), TimeProvider.System);
        var entrada = await registrar.Handle(new("token", centro, Guid.NewGuid()), CancellationToken.None);

        entrada.Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        await using var control = Contexto(_lector.Id);
        (await control.RegistrosAcceso.CountAsync(r => r.Tipo == TipoRegistroAcceso.Entrada)).Should().Be(0);
    }

    [Fact]
    public async Task Tras_revocar_el_consentimiento_las_evidencias_se_conservan_y_la_lectura_da_cero_filas()
    {
        // El certificado de aptitud se lee antes de revocar y se deja sin registrar: tras la revocación, intentarlo debe dar
        // «no encontrado». Con el de formación no serviría, porque ya tiene evidencia y responde YaRegistrada antes de leer.
        var noMedica = await RegistrarAsync(_formacion, _tipoFormacionX);
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
            (await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(_contrato.Id))
                .Select(d => d.DocumentoId).Should().Contain(_aptitudMarcada, "antes de revocar, el certificado se lee");

        await using (var contexto = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await contexto.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Should().BeEmpty("la revocación corta la lectura");
            (await lector.ArchivoAutorizadoAsync(_contrato.Id, _formacion)).Should().BeNull();

            (await contexto.EvidenciasInbound.Select(e => e.Id).ToListAsync()).Should().BeEquivalentTo([noMedica],
                "las copias son del Tenant del Cliente empresarial y la revocación no las toca");
            var porContrato = await new ObtenerEvidenciasInboundQueryHandler(contexto, contexto, contexto, Alcance(), Usuario(), new AutorizacionInboundQuePermite())
                .Handle(new(_contrato.Id), CancellationToken.None);
            porContrato.Should().ContainSingle("y se siguen consultando sin leer el otro Tenant");
        }

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var otra = await new RegistrarEvidenciaInboundCommandHandler(
                    contexto, contexto, contexto, contexto, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(contexto),
                    new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(Almacen(_lector.Id))),
                    Almacen(_lector.Id), new EvidenciaInboundRepository(contexto), contexto, TimeProvider.System, contexto, NullLogger<RegistrarEvidenciaInboundCommandHandler>.Instance,
                    new AutorizacionInboundQuePermite(), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), SerializarFechas(contexto), contexto, new VeredictoInboundRepository(contexto), contexto)
                .Handle(new(_contrato.Id, _aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto, Vistas(_aptitudMarcada),
                    HuellaVista: HuellaAptitud), CancellationToken.None);
            otra.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada, "revocada, ya no se registra ninguna evidencia nueva");
        }
    }

    /// <summary>
    /// Demo Inbound P6: la Gestora CAE del Tenant TCE (X) abre desde la cola el original del Tenant TEC (Y). Bajo runtime con
    /// contexto firmado: se sirve el binario descifrado con la clave de Y, y la función deja una sola fila Apertura en
    /// AccesosLecturaInbound de Y, con los mismos datos que un Listado (Tenant lector, contrato, autorización, usuario) y
    /// nada más; X no la ve.
    /// </summary>
    [Fact]
    public async Task La_apertura_desde_la_cola_sirve_el_original_y_deja_una_fila_Apertura_en_el_Tenant_TEC()
    {
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var abierto = await ArchivoParaValidar(contexto, Alcance(), Usuario()).Handle(new(_contrato.Id, _formacion), CancellationToken.None);

            abierto!.Contenido.Should().Equal(ContenidoOriginal);
            abierto.TipoMime.Should().Be("application/pdf");
            (await contexto.AccesosLecturaInbound.IgnoreQueryFilters().CountAsync())
                .Should().Be(0, "el registro es del Tenant TEC: RLS se lo oculta al Tenant TCE");
        }

        var acceso = (await AccesosEnElTenantPropietarioAsync()).Should().ContainSingle().Subject;
        (acceso.TenantId, acceso.Tipo, acceso.DocumentoId).Should().Be((_contratista.Id, TipoAccesoLecturaInbound.Apertura, (Guid?)_formacion));
        (acceso.TenantLectorId, acceso.ContratoAccesoId, acceso.ConsentimientoId, acceso.AutorizacionId, acceso.UsuarioId, acceso.TenantOrigenLectorId)
            .Should().Be((_lector.Id, _contrato.Id, (Guid?)_consentimiento, (Guid?)null, _usuarioLector, (Guid?)null),
                "desde B-09a2 la lectura la ampara el consentimiento de Y, no una autorización M1");
    }

    [Fact]
    public async Task La_apertura_desde_la_cola_niega_sin_traza_fuera_de_cartera_el_informe_de_salud_y_desde_otro_Tenant_TCE()
    {
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            (await ArchivoParaValidar(contexto, Alcance(), Usuario()).Handle(new(_contrato.Id, _informeSinMarca), CancellationToken.None))
                .Should().BeNull("el informe médico es de un tipo de salud sin marca: la base no lo concede");
            (await ArchivoParaValidar(contexto, new AlcanceDatosServiceFalso(clienteIds: [Guid.NewGuid()]), Usuario())
                    .Handle(new(_contrato.Id, _formacion), CancellationToken.None))
                .Should().BeNull("el Cliente empresarial del contrato no está en la Asignación de Cartera");
        }

        // Z, otro Tenant TCE, con «cartera» sobre el mismo Cliente empresarial: RLS no le deja ver el contrato de X.
        await using (var contexto = Contexto(_otro.Id, _usuarioOtro))
        {
            (await ArchivoParaValidar(contexto, Alcance(), new CurrentUserServiceFalso(_usuarioOtro, Roles.GestorCae, tenantOrigenId: _otro.Id))
                    .Handle(new(_contrato.Id, _formacion), CancellationToken.None))
                .Should().BeNull("el contrato es de otro Tenant TCE");
        }

        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty("ninguna negativa dio lectura ni dejó traza");

        // Control positivo: la misma apertura, con autoridad, sí deja su fila.
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
            (await ArchivoParaValidar(contexto, Alcance(), Usuario()).Handle(new(_contrato.Id, _formacion), CancellationToken.None))
                .Should().NotBeNull();
        (await AccesosEnElTenantPropietarioAsync()).Should().ContainSingle();
    }

    /// <summary>
    /// La ruta de la validación Inbound bajo runtime: el manejador real del endpoint y el handler real de la query, con RLS,
    /// filtro de Tenant y función de la base reales, pero sin el pipeline de MediatR ni la <c>AutorizacionInbound</c> real
    /// (las capacidades y el rol los prueban los tests de Application; aquí, el aislamiento entre Tenants TCE).
    /// Desde X sirve los bytes; desde Z (otro Tenant TCE), con el mismo contrato y Documento, responde lo mismo que con un
    /// contrato que no existe: 404, sin un byte ni cabecera de descarga. Es la prueba entre Tenants que pide
    /// <c>EndpointsQueSirvenBinariosEstanCatalogadosTests</c> para esta ruta.
    /// </summary>
    [Fact]
    public async Task La_ruta_de_la_validacion_no_sirve_ningun_byte_a_otro_Tenant_TCE_y_no_se_distingue_de_un_contrato_inexistente()
    {
        CaeManager.Web.Features.Inbound.Validacion.ArchivoValidacionInboundEndpoints.Plantilla
            .Should().Be("/inbound/validacion/contratos/{contratoAccesoId:guid}/documentos/{documentoId:guid}/archivo");

        var propia = await ServirLaRutaAsync(_lector.Id, _usuarioLector, Usuario(), _contrato.Id);
        propia.Estado.Should().Be(200, "control positivo: la Gestora CAE del Tenant TCE X abre el original autorizado");
        propia.Cuerpo.Should().Equal(ContenidoOriginal);

        var usuarioDeZ = new CurrentUserServiceFalso(_usuarioOtro, Roles.GestorCae, tenantOrigenId: _otro.Id);
        var ajena = await ServirLaRutaAsync(_otro.Id, _usuarioOtro, usuarioDeZ, _contrato.Id);
        var inexistente = await ServirLaRutaAsync(_otro.Id, _usuarioOtro, usuarioDeZ, Guid.NewGuid());

        ajena.Estado.Should().Be(404, "el contrato es de otro Tenant TCE");
        ajena.Cuerpo.Should().BeEmpty("no sale ningún byte del original del Tenant TEC");
        ajena.Cabeceras.Should().NotContainKey("Content-Disposition");
        ajena.Estado.Should().Be(inexistente.Estado, "un contrato ajeno no se distingue de uno que no existe");
        ajena.Cabeceras.Should().Equal(inexistente.Cabeceras, "ni por las cabeceras");

        (await AccesosEnElTenantPropietarioAsync()).Should().ContainSingle("solo la apertura de X deja su fila Apertura");
    }

    /// <summary>
    /// El visor de la pantalla pide la misma ruta que la descarga: deja la misma fila Apertura en el Tenant propietario, una por
    /// petición y sin nada que la distinga. A quien no tiene acceso le responde lo mismo que la descarga, sin fila y sin
    /// poderse incrustar.
    /// </summary>
    [Fact]
    public async Task El_visor_de_la_validacion_deja_el_mismo_rastro_que_la_descarga_y_ninguno_sin_acceso()
    {
        var descarga = await ServirLaRutaAsync(_lector.Id, _usuarioLector, Usuario(), _contrato.Id);
        var alVisor = await ServirLaRutaAsync(_lector.Id, _usuarioLector, Usuario(), _contrato.Id, visor: Guid.NewGuid());

        (descarga.Estado, alVisor.Estado).Should().Be((200, 200));
        alVisor.Cuerpo.Should().Equal(ContenidoOriginal).And.Equal(descarga.Cuerpo);
        alVisor.Cabeceras["X-Frame-Options"].Should().Be("SAMEORIGIN");
        descarga.Cabeceras.Should().NotContainKey("X-Frame-Options", "el DENY de la aplicación lo pone el middleware, que aquí no corre: la descarga no lo relaja");

        var accesos = await AccesosEnElTenantPropietarioAsync();
        accesos.Should().HaveCount(2, "una por petición");
        accesos.Select(Rastro).Distinct().Should().ContainSingle("el visor y la descarga no se distinguen")
            .Which.Should().Be((_contratista.Id, TipoAccesoLecturaInbound.Apertura, (Guid?)_formacion, _lector.Id, _contrato.Id,
                (Guid?)_consentimiento, (Guid?)null, _usuarioLector, (Guid?)null));

        var usuarioDeZ = new CurrentUserServiceFalso(_usuarioOtro, Roles.GestorCae, tenantOrigenId: _otro.Id);
        var ajena = await ServirLaRutaAsync(_otro.Id, _usuarioOtro, usuarioDeZ, _contrato.Id, visor: Guid.NewGuid());
        var descargaAjena = await ServirLaRutaAsync(_otro.Id, _usuarioOtro, usuarioDeZ, _contrato.Id);
        ajena.Estado.Should().Be(404).And.Be(descargaAjena.Estado);
        ajena.Cuerpo.Should().BeEmpty();
        ajena.Cabeceras.Should().Equal(descargaAjena.Cabeceras, "ni las cabeceras ni la incrustación cambian en una negativa");
        (await AccesosEnElTenantPropietarioAsync()).Should().HaveCount(2, "una negativa no deja traza");
    }

    private static (Guid, TipoAccesoLecturaInbound, Guid?, Guid, Guid, Guid?, Guid?, Guid?, Guid?) Rastro(AccesoLecturaInbound acceso) =>
        (acceso.TenantId, acceso.Tipo, acceso.DocumentoId, acceso.TenantLectorId, acceso.ContratoAccesoId,
            acceso.ConsentimientoId, acceso.AutorizacionId, acceso.UsuarioId, acceso.TenantOrigenLectorId);

    private async Task<(int Estado, byte[] Cuerpo, Dictionary<string, string> Cabeceras)> ServirLaRutaAsync(
        Guid tenantLector, Guid usuarioId, CurrentUserServiceFalso usuario, Guid contratoAccesoId, Guid? visor = null, Guid? documento = null)
    {
        await using var contexto = Contexto(tenantLector, usuarioId);
        var mediador = new DespachoALaQuery(consulta => ArchivoParaValidar(contexto, Alcance(), usuario).Handle(consulta, CancellationToken.None));
        var servicios = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
            Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(
                new Microsoft.Extensions.DependencyInjection.ServiceCollection()));
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = servicios };
        http.Response.Body = new MemoryStream();

        var resultado = await CaeManager.Web.Features.Inbound.Validacion.ArchivoValidacionInboundEndpoints.ServirAsync(
            contratoAccesoId, documento ?? _formacion, http, mediador,
            Options.Create(new CaeManager.Web.Features.Inbound.Validacion.OpcionesValidacionInbound { Habilitado = true }),
            NullLoggerFactory.Instance, new CaeManager.Web.Features.Inbound.Validacion.AperturasValidacionInbound(), usuario,
            new MedidorDelVisor(), CancellationToken.None, apertura: null, visor: visor);
        await resultado.ExecuteAsync(http);

        return (http.Response.StatusCode, ((MemoryStream)http.Response.Body).ToArray(),
            http.Response.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Lleva la query del endpoint al handler real; cualquier otra petición es un error del test.</summary>
    private sealed class DespachoALaQuery(
        Func<ObtenerArchivoParaValidarInboundQuery, Task<ContenidoArchivoInboundDto?>> despachar) : MediatR.ISender
    {
        public async Task<TResponse> Send<TResponse>(MediatR.IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not ObtenerArchivoParaValidarInboundQuery consulta)
                throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}.");
            var abierto = await despachar(consulta);
            return (TResponse)(object)abierto!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : MediatR.IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(MediatR.IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private ObtenerArchivoParaValidarInboundQueryHandler ArchivoParaValidar(
        CaeManagerDbContext contexto, AlcanceDatosServiceFalso alcance, CurrentUserServiceFalso usuario) =>
        new(contexto, alcance, usuario, new LectorDocumentosInboundEnBase(contexto),
            new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(
                new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(Almacen(_lector.Id))),
            new AutorizacionInboundQuePermite(), contexto, contexto);

    [Fact]
    public async Task Una_renuncia_no_se_lee_entre_Tenants_aunque_su_tipo_sea_el_del_certificado()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        async Task<bool> SeLeeAsync()
        {
            var listado = (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Any(d => d.DocumentoId == _aptitudMarcada);
            (await lector.ArchivoAutorizadoAsync(_contrato.Id, _aptitudMarcada) is not null).Should().Be(listado);
            (await LeerCertificadoBloqueadoAsync(contexto, _aptitudMarcada, _referenciaAptitud)).Any().Should().Be(listado);
            return listado;
        }
        async Task MarcarRenunciaAsync(bool esRenuncia)
        {
            await using var tec = Contexto(_contratista.Id);
            var documento = await tec.Documentos.SingleAsync(d => d.Id == _aptitudMarcada);
            var tipo = await tec.TiposDocumento.SingleAsync(t => t.Id == documento.TipoDocumentoId);
            tipo.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
            documento.EstablecerDatosAdicionales(tipo, horas: null, nivel: null, esRenuncia);
            await tec.SaveChangesAsync();
        }

        (await SeLeeAsync()).Should().BeTrue("el certificado sí se lee");
        await MarcarRenunciaAsync(true);
        (await SeLeeAsync()).Should().BeFalse("la renuncia sigue sin verse");
        (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Should().Contain(d => d.DocumentoId == _formacion);
        await MarcarRenunciaAsync(false);
        (await SeLeeAsync()).Should().BeTrue();
    }

    /// <summary>
    /// El certificado se abre desde la cola también con la medición en sombra encendida, y no deja propuesta. Si la captura
    /// dejara de excluirlo, el bloqueo que usa no confirma su archivo y la apertura se negaría.
    /// </summary>
    [Fact]
    public async Task La_medicion_en_sombra_excluye_el_certificado_de_aptitud()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var captura = new CapturaSombraInbound(new TenantsSombraInbound(new HashSet<Guid> { _lector.Id }),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), Usuario(), new AutorizacionInboundQuePermite(), Alcance(),
            contexto, contexto, contexto, contexto, contexto, SerializarFechas(contexto),
            new CaeManager.Infrastructure.Inbound.Persistence.RegistroSombraInbound(contexto), TimeProvider.System);
        var handler = new ObtenerArchivoParaValidarInboundQueryHandler(contexto, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(contexto),
            new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(
                new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(Almacen(_lector.Id))),
            new AutorizacionInboundQuePermite(), contexto, contexto, sombra: captura);

        (await handler.Handle(new(_contrato.Id, _aptitudMarcada), CancellationToken.None))!.Contenido.Should().Equal(ContenidoAptitud);

        await using var propietario = Contexto(_lector.Id);
        (await propietario.ObservacionesSombraInbound.CountAsync()).Should().Be(0);
    }

    /// <summary>
    /// La copia del certificado bajo runtime, con el manejador, la query, el almacén y el registro reales. Es la prueba entre
    /// Tenants que pide <c>EndpointsQueSirvenBinariosEstanCatalogadosTests</c> para su ruta.
    /// </summary>
    [Fact]
    public async Task La_copia_del_certificado_se_abre_con_registro_tras_retirar_la_lectura_y_no_desde_otro_Tenant()
    {
        CaeManager.Web.Features.Inbound.ContratosAcceso.CopiaCertificadoAptitudEndpoints.Plantilla
            .Should().Be("/inbound/evidencias/{evidenciaId:guid}/certificado");
        var evidencia = await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto);
        var deFormacion = await RegistrarAsync(_formacion, _tipoFormacionX);

        // El Tenant TEC sustituye el original y revoca, y el contrato termina: la copia es del Tenant TCE y se sigue abriendo.
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var original = await tec.Documentos.SingleAsync(d => d.Id == _aptitudMarcada);
            var nuevo = Documento.DeTrabajador(_ana, original.TipoDocumentoId, _hoy, VigenciaDocumento.VenceEl(_hoy.AddYears(2)),
                $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
            tec.Documentos.Add(nuevo);
            await tec.SaveChangesAsync();
            original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await tec.SaveChangesAsync();
            (await tec.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }
        await using (var tce = Contexto(_lector.Id))
        {
            (await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id)).Finalizar(_hoy, _hoy);
            await tce.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
            (await new LectorDocumentosInboundEnBase(contexto).ArchivoAutorizadoAsync(_contrato.Id, _aptitudMarcada))
                .Should().BeNull("el original ya no se lee");
        // El Tenant TCE renombra su tipo y lo deja de clasificar como salud: la apertura se registra igual y se nombra por lo que es.
        (await EjecutarComoPropietarioAsync("UPDATE \"TiposDocumento\" SET \"Nombre\" = 'Otros', \"SoloConclusionAptitud\" = false, " +
            $"\"Sensibilidad\" = 'DatosPersonales' WHERE \"Id\" = '{_tipoAptitudX}'")).Should().BeNull();

        var propia = await ServirCopiaAsync(_lector.Id, _usuarioLector, evidencia);
        propia.Estado.Should().Be(200);
        propia.Cuerpo.Should().Equal(ContenidoAptitud);

        var ajena = await ServirCopiaAsync(_otro.Id, _usuarioOtro, evidencia);
        var tenantTec = await ServirCopiaAsync(_contratista.Id, _usuarioContratista, evidencia);
        var inexistente = await ServirCopiaAsync(_otro.Id, _usuarioOtro, Guid.NewGuid());
        var otroTipo = await ServirCopiaAsync(_lector.Id, _usuarioLector, deFormacion);
        foreach (var negada in new[] { ajena, tenantTec, inexistente, otroTipo })
        {
            (negada.Estado, negada.Cuerpo.Length).Should().Be((404, 0));
            negada.Cabeceras.Should().Equal(inexistente.Cabeceras).And.NotContainKey("Content-Disposition");
        }

        await using var lector = Contexto(_lector.Id);
        var registro = await lector.RegistrosAccesoDocumentoSensible.AsNoTracking().SingleAsync();
        (registro.TenantId, registro.DocumentoId, registro.ActorRealUsuarioId).Should().Be((_lector.Id, evidencia, (Guid?)_usuarioLector));
        registro.Sensibilidad.Should().Be(SensibilidadDocumental.CategoriaEspecialSalud);
        var accesos = await new CaeManager.Application.Auditoria.Queries.ObtenerAccesosDocumentosSensiblesQueryHandler(
                lector, lector, lector, [new TitulosEvidenciasInbound(lector, lector)])
            .Handle(new(), CancellationToken.None);
        accesos.Elementos.Should().ContainSingle().Which.DocumentoTitulo.Should().Be(
            TipoDocumento.NombreCertificadoAptitud,
            "el Administrador ve qué se abrió, no un identificador");
        foreach (var tenant in new[] { _otro.Id, _contratista.Id })
        {
            await using var otro = Contexto(tenant);
            (await otro.RegistrosAccesoDocumentoSensible.CountAsync()).Should().Be(0);
        }
    }

    private async Task<(int Estado, byte[] Cuerpo, Dictionary<string, string> Cabeceras)> ServirCopiaAsync(
        Guid tenant, Guid usuarioId, Guid evidenciaId)
    {
        await using var contexto = Contexto(tenant, usuarioId);
        var handler = new ObtenerCopiaCertificadoAptitudQueryHandler(contexto, contexto, Alcance(),
            new CurrentUserServiceFalso(usuarioId, Roles.GestorCae, tenantOrigenId: tenant), new AutorizacionInboundQuePermite(), Almacen(tenant),
            new CaeManager.Application.Auditoria.RegistroAccesoDocumentoSensibleService(contexto, contexto,
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuarioId)), new RegistroAccesoDocumentoSensibleRepository(
                    contexto, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance)),
            NullLogger<ObtenerCopiaCertificadoAptitudQueryHandler>.Instance);
        var servicios = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
            Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(
                new Microsoft.Extensions.DependencyInjection.ServiceCollection()));
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = servicios };
        http.Response.Body = new MemoryStream();

        var resultado = await CaeManager.Web.Features.Inbound.ContratosAcceso.CopiaCertificadoAptitudEndpoints.ServirAsync(
            evidenciaId, http, new DespachoALaCopia(handler), NullLoggerFactory.Instance, CancellationToken.None);
        await resultado.ExecuteAsync(http);

        return (http.Response.StatusCode, ((MemoryStream)http.Response.Body).ToArray(),
            http.Response.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase));
    }

    private sealed class DespachoALaCopia(ObtenerCopiaCertificadoAptitudQueryHandler handler) : MediatR.ISender
    {
        public async Task<TResponse> Send<TResponse>(MediatR.IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            (TResponse)(object)(await handler.Handle((ObtenerCopiaCertificadoAptitudQuery)(object)request, cancellationToken))!;

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : MediatR.IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(MediatR.IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static string Huella(byte[] contenido) => Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();

    private async Task<Guid> RegistrarAsync(Guid documento, Guid tipo, ConclusionAptitud? conclusion = null, string? huella = null, string numeroVisto = "12345678Z")
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var resultado = await CrearRegistro(contexto, contexto)
            .Handle(new(_contrato.Id, documento, tipo, conclusion, Vistas(documento),
                HuellaVista: huella ?? (conclusion is null ? HuellaOriginal : HuellaAptitud))
            { IdentidadVista = new(numeroVisto), Visualizacion = new(_usuarioLector, documento, huella ?? (conclusion is null ? HuellaOriginal : HuellaAptitud)) }, CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue(resultado.EsExitoso ? null : resultado.Error.Mensaje);
        return resultado.Valor;
    }

    private async Task<EvidenciaInboundDto> LeerEvidenciaAsync(Guid id)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var vista = await new ObtenerEvidenciaInboundPorIdQueryHandler(
            contexto, contexto, contexto, Alcance(), Usuario(), new AutorizacionInboundQuePermite())
            .Handle(new(id), CancellationToken.None);
        vista.Should().NotBeNull();
        return vista!;
    }

    private async Task<EvidenciaInboundDto> RegistrarRechazadaAsync()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var resultado = await CrearRegistro(contexto, contexto).Handle(
            new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion),
                new(CausaRechazoEvidenciaInbound.DatosErroneos, "Datos incorrectos"), HuellaVista: HuellaOriginal)
            { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();
        return await LeerEvidenciaAsync(resultado.Valor);
    }

    private RegistrarEvidenciaInboundCommandHandler CrearRegistro(CaeManagerDbContext contexto, IUnitOfWork unidad,
        IAlcanceDatosService? alcance = null, IInvalidadorAlcance? invalidador = null, TimeProvider? reloj = null, ICurrentUserService? usuario = null,
        ILectorDocumentosInbound? lector = null)
    {
        var almacen = Almacen(_lector.Id);
        return new(contexto, contexto, contexto, contexto, alcance ?? Alcance(), usuario ?? Usuario(),
            lector ?? new LectorDocumentosInboundEnBase(contexto),
            new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(
                new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(almacen)), almacen,
            new EvidenciaInboundRepository(contexto), unidad, reloj ?? TimeProvider.System, contexto,
            NullLogger<RegistrarEvidenciaInboundCommandHandler>.Instance, new AutorizacionInboundQuePermite(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), SerializarFechas(contexto, invalidador), contexto, new VeredictoInboundRepository(contexto), contexto);
    }

    private RechazarEvidenciaInboundCommandHandler CrearRechazo(CaeManagerDbContext contexto) =>
        new(new EvidenciaInboundRepository(contexto), contexto, Alcance(), Usuario(),
            contexto, TimeProvider.System, new AutorizacionInboundQuePermite());

    private ValidarEvidenciaInboundCommandHandler CrearRevalidacion(CaeManagerDbContext contexto, IUnitOfWork unidad,
        IAlcanceDatosService? alcance = null, IInvalidadorAlcance? invalidador = null) =>
        new(new EvidenciaInboundRepository(contexto), contexto, alcance ?? Alcance(), Usuario(), unidad, TimeProvider.System,
            new AutorizacionInboundQuePermite(), SerializarFechas(contexto, invalidador), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)));

    private static SerializacionFechasDocumentoOriginal SerializarFechas(CaeManagerDbContext contexto, IInvalidadorAlcance? invalidador = null) =>
        new(contexto, new TransaccionDeComando(contexto, invalidador), invalidador ?? new InvalidadorAlcanceInerte(),
            new LectorDocumentosInboundEnBase(contexto));

    private enum ModoBloqueoPrueba { Update, KeyShare }

    // FOR KEY SHARE también hace esperar al FOR UPDATE del comando, pero deja pasar un FOR SHARE de otra conexión.
    private async Task<T> CambiarMientrasEsperaElBloqueoAsync<T>(Func<Task<T>> comando, Func<CaeManagerDbContext, Task> cambiar,
        ModoBloqueoPrueba bloqueoDeLaPrueba = ModoBloqueoPrueba.Update, Guid? documento = null)
    {
        var original = documento ?? _formacion;
        await using var contexto = Contexto(_contratista.Id, _usuarioContratista);
        Task<T>? veredicto = null;
        try
        {
            await using var transaccion = await contexto.Database.BeginTransactionAsync();
            var bloqueadas = bloqueoDeLaPrueba == ModoBloqueoPrueba.KeyShare
                ? await contexto.Database.SqlQuery<Guid>($"""
                    SELECT "Id" AS "Value" FROM public."Documentos" WHERE "Id" = {original} FOR KEY SHARE
                    """).ToListAsync()
                : await contexto.Database.SqlQuery<Guid>($"""
                    SELECT "Id" AS "Value" FROM public."Documentos" WHERE "Id" = {original} FOR UPDATE
                    """).ToListAsync();
            bloqueadas.Should().Equal(original);
            veredicto = comando();
            (await EsperaAlBloqueanteAsync(Pid(contexto))).Should().BeTrue("la operación espera por la fila del Documento original");
            await cambiar(contexto);
            await transaccion.CommitAsync();
        }
        finally
        {
            if (veredicto is not null)
                await ((Task)veredicto).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        return await veredicto!;
    }

    private static int Pid(CaeManagerDbContext contexto) =>
        ((NpgsqlConnection)contexto.Database.GetDbConnection()).ProcessID;

    private async Task<bool> EsperaAlBloqueanteAsync(int bloqueante, Task? operacion = null)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        var limite = DateTime.UtcNow.AddSeconds(15);
        await using var consulta = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_stat_activity a
                            WHERE a.datname = pg_catalog.current_database() AND a.wait_event_type = 'Lock'
                              AND @bloqueante = ANY (pg_catalog.pg_blocking_pids(a.pid)))
            """, conexion);
        consulta.Parameters.AddWithValue("bloqueante", bloqueante);
        do
        {
            if ((bool)(await consulta.ExecuteScalarAsync())!)
                return true;
            await Task.Delay(100);
        }
        while (operacion?.IsCompleted != true && DateTime.UtcNow < limite);

        return false;
    }

    // Retiene el COMMIT del contexto que lo lleva hasta que el test lo suelta.
    private sealed class PausaAntesDelCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public TaskCompletionSource<int> Alcanzada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Soltar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Alcanzada.TrySetResult(((NpgsqlConnection)transaction.Connection!).ProcessID);
            await Soltar.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            return result;
        }
    }

    private sealed class UnidadDeTrabajoDePrueba(Func<CancellationToken, Task<int>> guardar) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => guardar(cancellationToken);
    }

    private sealed class FalloAntesDelCommit(Exception fallo) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => throw fallo;
    }

    private sealed class FalloDespuesDelCommit(Exception fallo) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) => throw fallo;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cola_revocada_antes_o_durante_la_lectura_no_entrega_datos(bool antes)
    {
        var cartera = new CarteraMemoizada(_cliente);
        await ((IAlcanceDatosService)cartera).ObtenerClienteIdsVisiblesAsync(default);
        if (antes)
            cartera.Revocar();
        var pausa = new PausaContratosCola();
        await using var db = Contexto(_lector.Id, _usuarioLector, extra: antes ? null : pausa);
        var consulta = new ObtenerColaValidacionInboundQueryHandler(db, cartera, Usuario(), new LectorDocumentosInboundEnBase(db),
            db, db, db, db, db, new AutorizacionInboundQuePermite(), db);
        var pendiente = consulta.Handle(new(), default);
        if (!antes)
        {
            await Task.WhenAny(pendiente, pausa.Leidos.Task).WaitAsync(TimeSpan.FromSeconds(30));
            cartera.Revocar();
            pausa.Continuar.TrySetResult();
        }
        (await pendiente).Should().BeEmpty();
        if (!antes)
            pausa.Leidos.Task.IsCompleted.Should().BeTrue();
        else
            (await AccesosEnElTenantPropietarioAsync()).Should().NotContain(a => a.Tipo == TipoAccesoLecturaInbound.Listado);
    }

    private sealed class PausaContratosCola : DbCommandInterceptor
    {
        public TaskCompletionSource Leidos { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continuar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"ContratosAcceso\"", StringComparison.Ordinal) && Leidos.TrySetResult())
                await Continuar.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    private sealed class CarteraMemoizada(Guid clienteEmpresarialId, params Guid[] permanentes) : AlcanceDatosServiceFalso(clienteIds: []),
        IAlcanceDatosService, IInvalidadorAlcance
    {
        private IReadOnlyList<Guid>? _memo;
        private volatile bool _revocada;

        Task<IReadOnlyList<Guid>?> IAlcanceDatosService.ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>?>(_memo ??= _revocada ? permanentes : [clienteEmpresarialId, .. permanentes]);

        public void Revocar() => _revocada = true;
        public void Invalidar() => _memo = null;
    }

    // Las fechas con las que se sembró cada original: las que el Gestor CAE vería en la cola.
    private FechasDocumentoVistas Vistas(Guid documento) =>
        documento == _formacion ? new(_hoy.AddMonths(-2), _hoy.AddYears(1))
        : documento == _aptitudMarcada ? new(_hoy.AddMonths(-1), _hoy.AddYears(1))
        : new(_hoy.AddMonths(-1), null);

    // Una evidencia de solo conclusión insertada bajo runtime sin pasar por el lector ni el handler, para los tests que
    // miran la base y no la lectura entre Tenants.
    private async Task<Guid> InsertarMedicaAsync(ConclusionAptitud conclusion, Guid? trabajadorId = null, int meses = 1,
        Guid? documentoId = null, DateOnly? vencimiento = null)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var medica = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _contratista.Id, documentoId ?? _aptitudMarcada, _autorizacion), _tipoAptitudX,
            new EvidenciaInbound.Sujeto(trabajadorId ?? Guid.NewGuid(), "Ana Pérez", "12345678Z"), _hoy.AddMonths(-meses), vencimiento,
            soloConclusionAptitud: true, conclusion,
            new EvidenciaInbound.ArchivoCopiado($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", new string('c', 64)), _usuarioLector, DateTime.UtcNow);
        contexto.EvidenciasInbound.Add(medica);
        await contexto.SaveChangesAsync();
        return medica.Id;
    }

    private async Task<PostgresException?> EjecutarComoPropietarioAsync(string sentencia)
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(sentencia, propietario);
        try
        {
            (await orden.ExecuteNonQueryAsync()).Should().Be(1, $"control: la sentencia encuentra su fila ({sentencia})");
            return null;
        }
        catch (PostgresException error)
        {
            return error;
        }
    }

    private AlcanceDatosServiceFalso Alcance() => new(clienteIds: [_cliente]);

    private CurrentUserServiceFalso Usuario() => new(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id,
        huellaSello: HuellaSelloSeguridad.De(SelloDe(_usuarioLector)));

    private static string SelloDe(Guid cuenta) => $"sello-{cuenta:N}";
    private CurrentUserServiceFalso Relevo() => new(_relevoLector, Roles.GestorCae, tenantOrigenId: _lector.Id);

    // Ruta absoluta: el entorno de host no se usa.
    private DiskFileStorageService Almacen(Guid tenantId) =>
        new(Options.Create(new DiskFileStorageServiceOptions { Ruta = _rutaArchivos }), null!,
            new TenantActualAmbiental { TenantId = tenantId }, _proteccion, new AlertaOperativaInerte(),
            NullLogger<DiskFileStorageService>.Instance,
            new CaeManager.Application.Common.PresupuestoMemoriaDocumentos(
                Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));

    private async Task<List<AccesoLecturaInbound>> AccesosEnElTenantPropietarioAsync()
    {
        await using var contexto = Contexto(_contratista.Id);
        return await contexto.AccesosLecturaInbound.OrderBy(a => a.MomentoUtc).ToListAsync();
    }

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = SelloDe(id),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(
        Guid tenantId, Guid? usuario = null, string rol = Roles.GestorCae,
        IInterceptor? extra = null, int? plazasPool = null, bool conReintentos = false, bool conAuditoria = false)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, rol, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var cadena = usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena);
        if (plazasPool is { } plazas)
            cadena = new NpgsqlConnectionStringBuilder(cadena) { Pooling = true, MaxPoolSize = plazas, Timeout = 5 }.ConnectionString;
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(cadena, n =>
        {
            n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
            if (conReintentos)
                n.EnableRetryOnFailure(maxRetryCount: 1);
        });
        if (conAuditoria)
            opciones.AddInterceptors(new CaeManager.Infrastructure.Auditing.AuditoriaInterceptor(
                new ActorAuditoriaFijoFalso(usuario is { } autor ? ActorAuditoria.Normal(autor) : ActorAuditoria.SinResolver)));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        if (extra is not null)
            opciones.AddInterceptors(extra);
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class FirmanteQueAcepta(CredencialAcceso credencial, params Guid[] centros) : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencialParaFirmar) => throw new NotSupportedException();

        public CredencialVerificada Verificar(string? token) =>
            new("k1", credencial.Id, credencial.Serie,
                centros.Select(id => new CentroConFechaMaxima(id, DiaDeNegocio.Hoy().AddDays(30))).ToArray());

        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
