using System.Data.Common;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Exportacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Exportacion;

/// <summary>
/// Exportación completa de un Tenant propietario leída <b>como <c>cae_app_runtime</c></b>, sin usuario
/// (igual que el modo de CLI), con los interceptores de sellado y de sesión RLS de producción. Dos
/// Tenants propietarios con su Empresa, su Administrador y una credencial de portal cada uno: el zip
/// cifrado del primero trae lo suyo y nada del segundo, ni la contraseña de su propio portal. Y se niega
/// si la pide quien no es un Actor de Plataforma TALVEG con concesión AdminPlataforma vigente sobre ese Tenant, o si la
/// identidad de la conexión se salta RLS. La siembra va como propietario de la base, porque no es lo que
/// se mide.
/// </summary>
public class ExportacionCompletaTenantBajoRuntimeTests : IAsyncLifetime
{
    private const string ContrasenaPortal = "contrasena-del-portal-que-no-sale";
    private const string ContrasenaZip = "contrasena-del-zip-que-no-se-registra";

    /// <summary>El índice único de CIF por Tenant incluye las Empresas en la papelera.</summary>
    private const string CifEnPapelera = "A58818501";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _propietario = null!;
    private Guid _tenantA;
    private Guid _tenantB;
    private Guid _empresaA;
    private Guid _empresaB;
    private string _administradorA = null!;
    private string _administradorB = null!;
    private string _consultaA = null!;
    private Guid _tenantPlataforma;
    private Guid _actorId;
    private string _actor = null!;
    private string _actorSinConcesion = null!;
    private string _actorDeOtroTenant = null!;
    private string _actorCaducado = null!;
    private string _actorDesactivado = null!;
    private string _actorRevocado = null!;
    private string _actorBloqueoTemporal = null!;
    private string _actorGlobal = null!;
    private string _consultaConConcesion = null!;

    public async Task InitializeAsync()
    {
        _propietario = CrearPropietario();
        await _propietario.Database.MigrateAsync();

        var tenantA = new Tenant("Tenant propietario exportado");
        var tenantB = new Tenant("Tenant propietario ajeno");
        var tenantPlataforma = new Tenant("TALVEG", esPlataforma: true);
        _propietario.Tenants.AddRange(tenantA, tenantB, tenantPlataforma);
        await _propietario.SaveChangesAsync();
        (_tenantA, _tenantB, _tenantPlataforma) = (tenantA.Id, tenantB.Id, tenantPlataforma.Id);

        _propietario.ReclamacionesBuzonIntegracion.AddRange(
            new ReclamacionBuzonIntegracion("exportado@example.com", null, _tenantA, Guid.NewGuid(), DateTime.UtcNow),
            new ReclamacionBuzonIntegracion("ajeno@example.com", null, _tenantB, Guid.NewGuid(), DateTime.UtcNow));
        await _propietario.SaveChangesAsync();
        await EnvioAsync(_tenantA, "destinatario-exportado@example.com", "copia-exportada@example.com");
        await EnvioAsync(_tenantB, "destinatario-ajeno@example.com", "copia-ajena@example.com");

        var administrador = await _propietario.Roles.Where(r => r.Name == Roles.Administrador).Select(r => r.Id).SingleAsync();
        var consulta = await _propietario.Roles.Where(r => r.Name == Roles.Consulta).Select(r => r.Id).SingleAsync();

        _empresaA = await SembrarAsync(_tenantA, "Montajes Springfield");
        _empresaB = await SembrarAsync(_tenantB, "Montajes Shelbyville");
        (_, _administradorA) = await CuentaAsync(_tenantA, administrador);
        (var administradorBId, _administradorB) = await CuentaAsync(_tenantB, administrador);
        (_, _consultaA) = await CuentaAsync(_tenantA, consulta);

        var ahora = DateTime.UtcNow;
        (_actorId, _actor) = await CuentaAsync(_tenantPlataforma, administrador);
        (_, _actorSinConcesion) = await CuentaAsync(_tenantPlataforma, administrador);
        (var deOtroTenantId, _actorDeOtroTenant) = await CuentaAsync(_tenantPlataforma, administrador);
        (var caducadoId, _actorCaducado) = await CuentaAsync(_tenantPlataforma, administrador);
        (var desactivadoId, _actorDesactivado) = await CuentaAsync(_tenantPlataforma, administrador);
        (var revocadoId, _actorRevocado) = await CuentaAsync(_tenantPlataforma, administrador);
        (var temporalId, _actorBloqueoTemporal) = await CuentaAsync(_tenantPlataforma, administrador);
        (var globalId, _actorGlobal) = await CuentaAsync(_tenantPlataforma, administrador);
        (var consultaConConcesionId, _consultaConConcesion) = await CuentaAsync(_tenantA, consulta);
        var revocada = ConcesionPrivilegio.SobreTenants(revocadoId, CapacidadPrivilegio.AdminPlataforma, [_tenantA], ahora.AddMinutes(-10), null);
        revocada.Revocar(ahora);
        _propietario.ConcesionesPrivilegio.AddRange(
            revocada,
            ConcesionPrivilegio.SobreTenants(temporalId, CapacidadPrivilegio.AdminPlataforma, [_tenantA], ahora.AddMinutes(-10), null),
            ConcesionPrivilegio.Global(globalId, ahora.AddMinutes(-10), null),
            // Dato anómalo: una cuenta de un Tenant propietario con la concesión. Solo EsPlataforma la para.
            ConcesionPrivilegio.SobreTenants(consultaConConcesionId, CapacidadPrivilegio.AdminPlataforma, [_tenantA], ahora.AddMinutes(-10), null),
            ConcesionPrivilegio.SobreTenants(_actorId, CapacidadPrivilegio.AdminPlataforma, [_tenantA], ahora.AddMinutes(-10), null),
            ConcesionPrivilegio.SobreTenants(deOtroTenantId, CapacidadPrivilegio.AdminPlataforma, [_tenantB], ahora.AddMinutes(-10), null),
            ConcesionPrivilegio.SobreTenants(caducadoId, CapacidadPrivilegio.AdminPlataforma, [_tenantA], ahora.AddHours(-2), ahora.AddHours(-1)),
            ConcesionPrivilegio.SobreTenants(desactivadoId, CapacidadPrivilegio.AdminPlataforma, [_tenantA], ahora.AddMinutes(-10), null));
        await _propietario.SaveChangesAsync();
        await _propietario.Users.IgnoreQueryFilters().Where(u => u.Id == desactivadoId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.LockoutEnd, ApplicationUser.FinDeBloqueoDeCuentaDesactivada));

        await _propietario.Users.IgnoreQueryFilters().Where(u => u.Id == temporalId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.LockoutEnd, DateTimeOffset.UtcNow.AddDays(300)));

        // El correo del Actor también existe como cuenta de un Tenant propietario: solo cuenta la de la plataforma.
        await CuentaAsync(_tenantA, consulta, _actor);

        // Referencia cruzada: una fila de auditoría de A que nombra a la cuenta de B. La política de lectura
        // de cuentas deja ver a B bajo el contexto de A por esa referencia, así que lo que impide que B salga
        // en Usuario.json es el filtro explícito por Tenant de la exportación, no solo RLS.
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            _propietario.RegistrosAuditoria.Add(new RegistroAuditoria(
                "Empresa", _empresaA, "Modificado", null, null, administradorBId, TipoActorAuditoria.Persona));
            await _propietario.SaveChangesAsync();
        }
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Theory]
    [InlineData("descarte", 0)]
    [InlineData("corrección de fecha", 0)]
    [InlineData("materialización", 1)]
    [InlineData("otro tipo", 1)]
    [InlineData("otra empresa", 1)]
    [InlineData("ciclo", 1)]
    [InlineData("confirmación tardía", 0)]
    [InlineData("confirmación tardía", 2)]
    public async Task La_exportacion_reserva_la_misma_huella_hasta_que_termina_el_ultimo_cotejo_ciego(string caso, int renovaciones)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantA);
        var empresa = Empresa.CrearComoCliente("Cliente empresarial del Centro", "B10380186", false, null, null);
        var centro = new Centro(empresa.Id, empresa.Id, "Planta");
        var tipo = new TipoDocumento("Informe", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _propietario.AddRange(empresa, centro, tipo);
        await _propietario.SaveChangesAsync();
        var dia = new DateOnly(2026, 1, 1);
        var tardia = caso == "confirmación tardía";
        Documento? anterior = null;
        if (renovaciones > 0)
        {
            using var tec = AmbitoTenantExplicito.Establecer(_tenantB);
            var tipoTec = new TipoDocumento("Informe TEC", null, false, 1, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            anterior = Documento.DeEmpresa(_empresaB, tipoTec.Id, dia, VigenciaDocumento.NoCaduca, "anterior.pdf");
            _propietario.AddRange(tipoTec, anterior);
            await _propietario.SaveChangesAsync();
        }
        var anteriorId = anterior?.Id ?? Guid.NewGuid();
        var contrato = ContratoAcceso.Crear(empresa.Id, centro.Id, _empresaA, dia, null, null);
        _propietario.Add(contrato);
        await _propietario.SaveChangesAsync();
        var original = new VeredictoInbound.Objeto(contrato.Id, _tenantB, tardia ? anteriorId : Guid.NewGuid(),
            new string('b', 64), tipo.Id, dia, null);
        var resuelta = ObservacionSombraInbound.Crear(original, new("version-1"), PropuestaValidacionInbound.Validar,
            MotivoCotejoSombra.Coincidencia, true);
        _propietario.Add(resuelta);
        await _propietario.SaveChangesAsync();
        var autor = await _propietario.Users.Where(u => u.Email == _administradorA && u.TenantId == _tenantA)
            .Select(u => u.Id).SingleAsync();
        await using var firmado = CrearRuntime(new CurrentUserServiceFalso(autor, Roles.Administrador, _tenantA));
        var segundo = original with { DocumentoOrigenId = tardia ? Guid.NewGuid() : anteriorId };
        var copia = ObservacionSombraInbound.Crear(segundo, new("version-1"), PropuestaValidacionInbound.Validar,
            MotivoCotejoSombra.Coincidencia, true);
        await using var otra = CrearPropietario();
        await using var insercion = await otra.Database.BeginTransactionAsync();
        otra.Add(copia);
        await otra.SaveChangesAsync();
        var primero = original;
        var objeto = caso == "corrección de fecha" ? segundo with { FechaEmision = dia.AddDays(1) } : segundo;
        if (anterior is not null)
        {
            using var tec = AmbitoTenantExplicito.Establecer(_tenantB);
            var actual = anterior;
            for (var salto = 1; salto <= renovaciones; salto++)
            {
                var nuevo = actual.NuevoDelMismoTitular(dia.AddDays(salto), VigenciaDocumento.NoCaduca,
                    $"nuevo-{salto}.pdf", null, default);
                _propietario.Add(nuevo);
                actual.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                await _propietario.SaveChangesAsync();
                actual = nuevo;
            }
            actual.Id.Should().NotBe(anteriorId);
            // Simulamos enlaces que SustituirPor rechazaría. Solo cambia el dato que se quiere comprobar.
            var sucesor = _propietario.Documentos.Where(d => d.TenantId == _tenantB && d.Id == actual.Id);
            if (caso == "otro tipo")
            {
                var otroTipo = new TipoDocumento("Otro informe TEC", null, false, 1, AmbitoAplicacion.Empresa,
                    sensibilidad: SensibilidadDocumental.DatosPersonales);
                _propietario.Add(otroTipo);
                await _propietario.SaveChangesAsync();
                (await sucesor.ExecuteUpdateAsync(s => s.SetProperty(d => d.TipoDocumentoId, otroTipo.Id))).Should().Be(1);
            }
            else if (caso == "otra empresa")
            {
                var otraEmpresa = await SembrarAsync(_tenantB, "Otra empresa del mismo Tenant", "B10380186");
                (await sucesor.ExecuteUpdateAsync(s => s.SetProperty(d => d.EmpresaId, otraEmpresa))).Should().Be(1);
            }
            else if (caso == "ciclo")
            {
                (await sucesor.ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.SustituidoPorDocumentoId, anteriorId)
                    .SetProperty(d => d.SustituidoEnUtc, DateTime.UtcNow)
                    .SetProperty(d => d.MotivoSustitucion, MotivoSustitucionDocumento.Renovacion))).Should().Be(1);
            }
            var renovado = original with
            {
                DocumentoOrigenId = actual.Id,
                FechaEmision = actual.FechaEmision,
                HuellaOriginalSha256 = new string('c', 64)
            };
            // Con el COMMIT tardío se renueva la primera copia, la única visible al exportar.
            if (tardia)
                primero = renovado;
            else
                objeto = renovado;
        }
        var decision = VeredictoInbound.Validar(primero, ViaVeredictoInbound.Manual, autor, DateTime.UtcNow);
        firmado.Add(decision);
        var cierre = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, autor, DateTime.UtcNow);
        if (!tardia)
        {
            await insercion.CommitAsync();
            firmado.Add(cierre);
        }
        await firmado.SaveChangesAsync();
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        var evidencia = EvidenciaInbound.Registrar(new(contrato.Id, _tenantB, primero.DocumentoOrigenId, Guid.NewGuid()) { Revision = primero.Revision },
            tipo.Id, new(null, "Empresa", null), primero.FechaEmision, null, false, null,
            new($"{_tenantA:N}/informe.pdf", primero.HuellaOriginalSha256!), autor, DateTime.UtcNow);
        _propietario.Add(evidencia);
        await _propietario.SaveChangesAsync();
        async Task<string> Exportar()
        {
            using var destino = new MemoryStream();
            await using var runtime = CrearRuntime();
            if (caso == "ciclo")
                runtime.Database.SetCommandTimeout(TimeSpan.FromSeconds(10));
            await ExportacionCompletaTenant.ExportarAsync(runtime, new AlmacenVacio(), _tenantA, _actor, ContrasenaZip, destino);
            destino.Position = 0;
            using var zip = new ZipFile(destino, leaveOpen: true) { Password = ContrasenaZip };
            using var decisiones = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/VeredictoInbound.json")));
            decisiones.RootElement.GetArrayLength().Should().BeGreaterThan(0, "control positivo");
            decisiones.RootElement.GetRawText().Should().NotContain(nameof(VeredictoInbound.SelloAutorSha256));
            using var json = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/ObservacionSombraInbound.json")));
            return json.RootElement.GetRawText();
        }

        if (tardia)
        {
            // Retener el COMMIT de B tras el INSERT mientras A se materializa y sale en el ZIP.
            await using var barrera = await _propietario.Database.BeginTransactionAsync();
            var pid = ((NpgsqlConnection)otra.Database.GetDbConnection()).ProcessID;
            await _propietario.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({pid})");
            var espera = otra.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({pid})");
            using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!await _propietario.Database.SqlQuery<bool>($"""
                SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS "Value"
                """).SingleAsync(plazo.Token))
                await Task.Delay(20, plazo.Token);
            decision.Materializar(evidencia.Id, DateTime.UtcNow);
            await firmado.SaveChangesAsync();
            var exportado = await Exportar();
            await barrera.CommitAsync();
            await espera;
            await insercion.CommitAsync();
            exportado.Should().Contain(resuelta.Id.ToString()).And.NotContain(copia.Id.ToString());
            copia.PropuestaEnUtc.Should().BeBefore(decision.MaterializadoEnUtc!.Value);
            cierre = VeredictoInbound.Validar(segundo, ViaVeredictoInbound.Manual, autor, DateTime.UtcNow);
            firmado.Add(cierre);
            await firmado.SaveChangesAsync();
            await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        }
        else
        {
            decision.Materializar(evidencia.Id, DateTime.UtcNow);
            await firmado.SaveChangesAsync();
        }
        (await Exportar()).Should().Be("[]");
        if (caso == "descarte")
            cierre.Descartar(DateTime.UtcNow);
        else
        {
            var nueva = EvidenciaInbound.Registrar(new(contrato.Id, _tenantB, objeto.DocumentoOrigenId, Guid.NewGuid()) { Revision = objeto.Revision },
                tipo.Id, new(null, "Empresa", null), objeto.FechaEmision, null, false, null,
                new($"{_tenantA:N}/otra.pdf", objeto.HuellaOriginalSha256!), autor, DateTime.UtcNow);
            _propietario.Add(nueva);
            await _propietario.SaveChangesAsync();
            cierre.Materializar(nueva.Id, DateTime.UtcNow);
        }
        await firmado.SaveChangesAsync();
        if (caso is "otro tipo" or "otra empresa")
        {
            (await Exportar()).Should().Be("[]", "el veredicto de un documento de otro tipo o empresa no libera la reserva");
            return;
        }
        (await Exportar()).Should().Contain(resuelta.Id.ToString()).And.Contain(copia.Id.ToString());
        if (renovaciones > 0)
        {
            var observacionId = tardia ? resuelta.Id : copia.Id;
            static Task<DateTime?> LeerCierre(CaeManagerDbContext contexto, Guid id) =>
                contexto.Database.SqlQuery<DateTime?>($"SELECT public.app_inbound_cierre_reserva_sombra({id}) AS \"Value\"").SingleAsync();

            (await LeerCierre(firmado, observacionId)).Should().BeNull("una sesión con usuario no lee la muestra ciega");
            using var tec = AmbitoTenantExplicito.Establecer(_tenantB);
            await using var ajeno = CrearRuntime();
            (await LeerCierre(ajeno, observacionId)).Should().BeNull("el Tenant TEC no lee la reserva del Tenant TCE");
        }
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        await using var db = CrearRuntime();
        var informe = new InformeSombraInbound(db, new TenantActualPorAmbito(), new CurrentUserServiceFalso(),
            new TenantsSombraInbound(new HashSet<Guid> { _tenantA }), TimeProvider.System);
        var corte = DateTime.UtcNow;
        var fila = (await informe.MedirAsync(corte.AddHours(-1), corte, corte, default)).Single();
        fila.AprobacionesConfirmadas.Should().Be(tardia && renovaciones > 0 ? 0 : 1);
        fila.NoComparablesPorMotivo.GetValueOrDefault(MotivoExclusionSombra.ExposicionPrevia)
            .Should().Be(tardia ? 1 : 0);
        var cobertura = (await informe.MedirCapturaAsync(corte.AddHours(-1), corte, corte, default)).Single();
        cobertura.ConPropuestaOcultaYExposicion.Should().Be(tardia ? 1 : 0);
    }

    [Fact]
    public async Task La_exportacion_de_sombra_solo_trae_las_observaciones_del_Tenant_TCE_pedido()
    {
        async Task<(Guid Pendiente, Guid Visible)> SembrarObservacion(Guid tce, Guid empresaContratista)
        {
            using var ambito = AmbitoTenantExplicito.Establecer(tce);
            var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial del Centro", "B10380186", false, null, null);
            var centro = new Centro(clienteEmpresarial.Id, clienteEmpresarial.Id, "Centro de prueba");
            var tipo = new TipoDocumento("Documento de prueba en sombra", null, false, 1, AmbitoAplicacion.Empresa);
            _propietario.AddRange(clienteEmpresarial, centro, tipo);
            await _propietario.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(clienteEmpresarial.Id, centro.Id, empresaContratista,
                new DateOnly(2026, 1, 1), null, null);
            _propietario.ContratosAcceso.Add(contrato);
            await _propietario.SaveChangesAsync();
            var original = new VeredictoInbound.Objeto(contrato.Id, Guid.NewGuid(), Guid.NewGuid(),
                new string('b', 64), tipo.Id, new DateOnly(2026, 1, 2), null);
            var fila = ObservacionSombraInbound.Crear(original, new("reglas-1"), PropuestaValidacionInbound.Abstenerse,
                MotivoCotejoSombra.SinLectura, true);
            var visible = ObservacionSombraInbound.Crear(original with
            {
                DocumentoOrigenId = Guid.NewGuid(),
                HuellaOriginalSha256 = new string('c', 64)
            }, new("reglas-2"), PropuestaValidacionInbound.Abstenerse,
                MotivoCotejoSombra.SinLectura, false);
            _propietario.ObservacionesSombraInbound.AddRange(fila, visible);
            await _propietario.SaveChangesAsync();
            return (fila.Id, visible.Id);
        }

        var propia = await SembrarObservacion(_tenantA, _empresaA);
        var ajena = await SembrarObservacion(_tenantB, _empresaB);
        using var destino = new MemoryStream();
        await using var runtime = CrearRuntime();
        var resultado = await ExportacionCompletaTenant.ExportarAsync(
            runtime, new AlmacenVacio(), _tenantA, _actor, ContrasenaZip, destino);
        destino.Position = 0;
        using var zip = new ZipFile(destino, leaveOpen: true) { Password = ContrasenaZip };
        using var observaciones = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/ObservacionSombraInbound.json")));
        observaciones.RootElement.GetRawText().Should().Contain(propia.Visible.ToString())
            .And.NotContain(propia.Pendiente.ToString()).And.NotContain("reglas-1")
            .And.NotContain(ajena.Visible.ToString()).And.NotContain(ajena.Pendiente.ToString());
        resultado.Recuentos["ObservacionSombraInbound"].Should().Be(1);
    }

    [Fact]
    public async Task El_zip_trae_los_datos_del_Tenant_pedido_y_nada_del_ajeno_ni_secretos()
    {
        using var destino = new MemoryStream();
        await using (var runtime = CrearRuntime())
        {
            var resultado = await ExportacionCompletaTenant.ExportarAsync(
                runtime, new AlmacenVacio(), _tenantA, _actor, ContrasenaZip, destino);

            resultado.Recuentos["Empresa"].Should().Be(1);
            resultado.Recuentos["Usuario"].Should().Be(4);
            resultado.Recuentos["ReclamacionBuzonIntegracion"].Should().Be(1);
        }

        destino.Position = 0;
        using var zip = new ZipFile(destino, leaveOpen: true) { Password = ContrasenaZip };
        var entradas = zip.Cast<ZipEntry>().ToList();
        entradas.Should().OnlyContain(e => e.IsCrypted && e.AESKeySize == 256);
        var todo = new StringBuilder();
        foreach (var entrada in entradas)
        {
            using var lector = new StreamReader(zip.GetInputStream(entrada));
            todo.Append(await lector.ReadToEndAsync());
        }

        var texto = todo.ToString();
        texto.Should().Contain(_empresaA.ToString(), "control positivo: sin él, la ausencia de B no probaría nada");
        texto.Should().Contain(_administradorA);
        texto.Should().NotContain(_empresaB.ToString());
        texto.Should().NotContain(_tenantB.ToString());
        texto.Should().NotContain(_administradorB);
        texto.Should().NotContain("Shelbyville");
        texto.Should().NotContain(ContrasenaPortal);
        texto.Should().NotContain("PasswordHash").And.NotContain("SecurityStamp");
        texto.Should().NotContain(ContrasenaZip);
        texto.Should().NotContain("ajeno@example.com").And.NotContain("copia-ajena@example.com");

        using var manifiesto = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry(ArchivoExportacion.RutaManifiesto)));
        manifiesto.RootElement.GetProperty("tenantId").GetGuid().Should().Be(_tenantA);
        manifiesto.RootElement.GetProperty("sha256").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(entradas.Select(e => e.Name).Where(n => n != ArchivoExportacion.RutaManifiesto));

        using var empresas = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/Empresa.json")));
        empresas.RootElement.EnumerateArray().Select(e => e.GetProperty("TenantId").GetGuid()).Should().Equal(_tenantA);

        using var reclamaciones = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/ReclamacionBuzonIntegracion.json")));
        reclamaciones.RootElement.GetArrayLength().Should().Be(1);
        reclamaciones.RootElement[0].GetProperty("TenantPropietarioId").GetGuid().Should().Be(_tenantA);
        reclamaciones.RootElement[0].GetProperty("BuzonEmail").GetString().Should().Be("exportado@example.com");

        // Listas guardadas en un campo privado: salen con el nombre de la propiedad que las expone.
        using var envios = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/EnvioReclamacion.json")));
        var envio = envios.RootElement.EnumerateArray().Should().ContainSingle().Subject;
        envio.GetProperty("Entregados").EnumerateArray().Select(d => d.GetString()).Should().Equal("destinatario-exportado@example.com");
        envio.GetProperty("EntregadosEnCopia").EnumerateArray().Select(d => d.GetString()).Should().Equal("copia-exportada@example.com");

        await using var control = CrearPropietario();
        var auditoria = await control.RegistrosAuditoria.IgnoreQueryFilters()
            .Where(r => r.TenantId == _tenantA && r.EntidadId == _tenantA && r.Accion == RegistroAuditoria.AccionExportacion)
            .ToListAsync();
        auditoria.Should().HaveCount(2, "la exportación queda en la auditoría del Tenant propietario al empezar y al terminar");
        auditoria.Should().OnlyContain(r => r.ActorRealUsuarioId == null && r.UsuarioId == null &&
                                            r.TipoActor == TipoActorAuditoria.Desconocido &&
                                            r.ViaAcceso == TipoViaAccesoAuditoria.Desconocida);
        auditoria.Should().OnlyContain(r => r.DatosDespues!.Contains($"\"actorRealDeclaradoUsuarioId\":\"{_actorId}\"") &&
                                            r.DatosDespues.Contains("\"usuarioSimuladoId\":null") &&
                                            !r.DatosDespues.Contains(ContrasenaZip));
        manifiesto.RootElement.GetProperty("noIncluido").EnumerateObject().Should().NotBeEmpty();
        manifiesto.RootElement.GetProperty("noIncluido").GetProperty("Observaciones en sombra pendientes de decisión humana")
            .GetString().Should().Contain("En el mismo contrato, cuenta el veredicto del documento original")
            .And.Contain("o de cualquiera de los que lo hayan sustituido");
        zip.GetEntry("datos/PropuestaSubcontratacionTec.json").Should().BeNull();
        manifiesto.RootElement.GetProperty("noIncluido").GetProperty("PropuestasSubcontratacionTec")
            .GetString().Should().NotBeNullOrWhiteSpace();

        // Decisión de Legal y cumplimiento (2026-11-17): la actividad de Soporte TALVEG no es dato del Tenant
        // propietario; se declara en el manifiesto y no sale como fichero vacío.
        entradas.Select(e => e.Name).Should().NotContain("datos/RegistroActividadSoporte.json");
        entradas.Select(e => e.Name).Should().Contain("datos/ObservacionSombraInbound.json");
        manifiesto.RootElement.GetProperty("noIncluido")
            .GetProperty(ExportacionCompletaTenant.NoIncluidoActividadSoporte).GetString().Should().Be(
                "registro de seguridad del que TALVEG es responsable; disponible a petición como información de cumplimiento (DPA § 10.1, art. 28.3.h RGPD)");
    }

    [Fact]
    public async Task Un_fallo_transitorio_a_mitad_reescribe_el_zip_entero_y_no_repite_la_auditoria()
    {
        using var destino = new MemoryStream();
        var corte = new CorteAlLeerUsuarios(destino);
        await using (var runtime = CrearRuntime(interceptores: corte))
        {
            var resultado = await ExportacionCompletaTenant.ExportarAsync(
                runtime, new AlmacenVacio(), _tenantA, _actor, ContrasenaZip, destino);

            resultado.Recuentos["Empresa"].Should().Be(1);
            resultado.Recuentos["Usuario"].Should().Be(4);
        }

        corte.BytesYaEscritos.Should().BePositive("el fallo tiene que llegar con el primer zip empezado");
        destino.Length.Should().BeLessThan(CorteAlLeerUsuarios.Relleno, "del primer intento no queda ni la cola");
        Encoding.Latin1.GetString(destino.ToArray()).Split("datos/Tenant.json").Should().HaveCount(3,
            "un zip nombra cada fichero dos veces, en su cabecera y en el índice: nada del primer intento sigue ahí");

        destino.Position = 0;
        using var zip = new ZipFile(destino, leaveOpen: true) { Password = ContrasenaZip };
        using var empresas = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/Empresa.json")));
        empresas.RootElement.EnumerateArray().Select(e => e.GetProperty("Id").GetGuid()).Should().Equal(_empresaA);
        zip.GetEntry(ArchivoExportacion.RutaManifiesto).Should().NotBeNull();

        await using var control = CrearPropietario();
        var fases = await control.RegistrosAuditoria.IgnoreQueryFilters()
            .Where(r => r.EntidadId == _tenantA && r.Accion == RegistroAuditoria.AccionExportacion)
            .Select(r => r.DatosDespues!).ToListAsync();
        fases.Select(d => JsonDocument.Parse(d).RootElement.GetProperty("fase").GetString())
            .Should().BeEquivalentTo("Iniciada", "Completada");
    }

    [Fact]
    public async Task La_papelera_sale_marcada_sin_secretos_y_sin_filas_de_otro_Tenant()
    {
        var enPapeleraA = await SembrarAsync(_tenantA, "Empresa en la papelera de A", CifEnPapelera, eliminada: true);
        var enPapeleraB = await SembrarAsync(_tenantB, "Empresa en la papelera de B", CifEnPapelera, eliminada: true);

        using var destino = new MemoryStream();
        await using (var runtime = CrearRuntime())
        {
            var resultado = await ExportacionCompletaTenant.ExportarAsync(
                runtime, new AlmacenVacio(), _tenantA, _actor, ContrasenaZip, destino);

            resultado.Recuentos["Empresa"].Should().Be(2);
            resultado.Recuentos[ExportacionCompletaTenant.RecuentoEnPapelera].Should().Be(1);
        }

        destino.Position = 0;
        using var zip = new ZipFile(destino, leaveOpen: true) { Password = ContrasenaZip };
        using var empresas = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/Empresa.json")));
        empresas.RootElement.EnumerateArray()
            .ToDictionary(e => e.GetProperty("Id").GetGuid(), e => e.GetProperty("EstaEliminado").GetBoolean())
            .Should().BeEquivalentTo(new Dictionary<Guid, bool> { [_empresaA] = false, [enPapeleraA] = true });

        var todo = new StringBuilder();
        foreach (var entrada in zip.Cast<ZipEntry>())
        {
            using var lector = new StreamReader(zip.GetInputStream(entrada));
            todo.Append(await lector.ReadToEndAsync());
        }

        todo.ToString().Should().NotContain(enPapeleraB.ToString());
        todo.ToString().Should().NotContain(ContrasenaPortal, "la credencial de una Empresa en la papelera sigue sin salir");

        using var manifiesto = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry(ArchivoExportacion.RutaManifiesto)));
        manifiesto.RootElement.GetProperty("noIncluido").EnumerateObject().Select(p => p.Name)
            .Should().NotContain("Filas con borrado lógico");
    }

    [Fact]
    public async Task Se_niega_si_no_la_pide_un_Actor_de_Plataforma_con_concesion_vigente_sobre_el_Tenant()
    {
        string[] rechazados =
        [
            _administradorA, _consultaA, _administradorB, _actorSinConcesion, _actorDeOtroTenant,
            _actorCaducado, _actorDesactivado, _actorRevocado, _consultaConConcesion, "nadie@exportacion.local",
        ];

        foreach (var correo in rechazados)
        {
            await using var runtime = CrearRuntime();
            var exportar = () => ExportacionCompletaTenant.ExportarAsync(
                runtime, new AlmacenVacio(), _tenantA, correo, ContrasenaZip, new MemoryStream());

            await exportar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Actor de Plataforma TALVEG activo*");
        }

        await using var control = CrearPropietario();
        (await control.RegistrosAuditoria.IgnoreQueryFilters()
                .CountAsync(r => r.TenantId == _tenantA && r.Accion == RegistroAuditoria.AccionExportacion))
            .Should().Be(0, "un rechazo no llega a abrir la exportación");
    }

    [Fact]
    public async Task La_acepta_una_concesion_global_y_un_bloqueo_temporal_no_desactiva()
    {
        foreach (var correo in new[] { _actorGlobal, _actorBloqueoTemporal })
        {
            await using var runtime = CrearRuntime();
            var resultado = await ExportacionCompletaTenant.ExportarAsync(
                runtime, new AlmacenVacio(), _tenantA, correo, ContrasenaZip, new MemoryStream());

            resultado.TenantId.Should().Be(_tenantA);
        }
    }

    [Fact]
    public async Task El_Tenant_propietario_no_gana_lectura_de_la_cuenta_del_Actor()
    {
        await using (var runtime = CrearRuntime())
            await ExportacionCompletaTenant.ExportarAsync(runtime, new AlmacenVacio(), _tenantA, _actor, ContrasenaZip, new MemoryStream());

        await using var lector = CrearRuntime();
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantA);

        (await lector.Users.IgnoreQueryFilters().CountAsync(u => u.TenantId == _tenantA))
            .Should().Be(4, "control positivo: sin él, no ver al Actor no probaría nada");
        (await lector.Users.IgnoreQueryFilters().CountAsync(u => u.TenantId == _tenantPlataforma && u.Id == _actorId)).Should().Be(0);
    }

    [Fact]
    public async Task La_funcion_de_la_base_solo_la_ejecuta_el_runtime()
    {
        await using var control = CrearPropietario();
        var conExecute = await control.Database.SqlQuery<string>($$"""
            SELECT r.rolname AS "Value" FROM pg_roles r
            WHERE r.rolname IN ('cae_app_runtime', 'cae_app_soporte', 'cae_app_aprovisionamiento')
              AND has_function_privilege(r.rolname, 'public.app_actor_plataforma_que_exporta(text, uuid)', 'EXECUTE')
            """).ToListAsync();

        conExecute.Should().Equal("cae_app_runtime");
    }

    [Fact]
    public async Task Se_niega_con_una_identidad_que_se_salta_RLS()
    {
        await using var propietario = CrearPropietario();

        var exportar = () => ExportacionCompletaTenant.ExportarAsync(
            propietario, new AlmacenVacio(), _tenantA, _actor, ContrasenaZip, new MemoryStream());

        await exportar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*exenta de RLS*");
    }

    private async Task<Guid> SembrarAsync(Guid tenantId, string razonSocial, string cif = "B12345674", bool eliminada = false)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var empresa = new Empresa(razonSocial, cif);
        _propietario.Empresas.Add(empresa);
        _propietario.CredencialesAccesoEmpresa.Add(new CredencialAccesoEmpresa(
            empresa.Id, "https://portal.example", "Empresa en el portal", "usuario-portal", ContrasenaPortal));
        if (eliminada)
            empresa.MarcarComoEliminado(Guid.NewGuid());
        await _propietario.SaveChangesAsync();
        return empresa.Id;
    }

    private async Task EnvioAsync(Guid tenantId, string destinatario, string enCopia)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var envio = EnvioReclamacion.Iniciar(Guid.NewGuid(), new string('a', EnvioReclamacion.LongitudHuella), DateTime.UtcNow);
        envio.RegistrarEntrega(destinatario, enCopia: false);
        envio.RegistrarEntrega(enCopia, enCopia: true);
        _propietario.EnviosReclamacion.Add(envio);
        await _propietario.SaveChangesAsync();
    }

    private async Task<(Guid Id, string Correo)> CuentaAsync(Guid tenantId, Guid rolId, string? correoFijo = null)
    {
        var id = Guid.NewGuid();
        var correo = correoFijo ?? $"{id:N}@exportacion.local";
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        _propietario.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = id.ToString("N"),
            NormalizedUserName = id.ToString("N").ToUpperInvariant(),
            Email = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            PasswordHash = "hash-que-no-sale",
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
        });
        _propietario.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
        await _propietario.SaveChangesAsync();
        return (id, correo);
    }

    private CaeManagerDbContext CrearPropietario()
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>
    /// Como el modo de CLI: sin usuario ni sesión, con los reintentos de producción (<c>ConfiguracionDeContexto</c>); el
    /// Tenant sale solo del ámbito explícito.
    /// </summary>
    private CaeManagerDbContext CrearRuntime(CurrentUserServiceFalso? usuario = null, params IInterceptor[] interceptores)
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql => npgsql.EnableRetryOnFailure())
            .AddInterceptors(interceptores)
            .AddInterceptors(
                new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinClienteActivo(), usuario ?? new CurrentUserServiceFalso(), BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Un corte transitorio, una sola vez, al leer los Usuarios: las demás tablas ya están en el zip.</summary>
    private sealed class CorteAlLeerUsuarios(Stream destino) : DbCommandInterceptor
    {
        public const int Relleno = 1024 * 1024;

        public long BytesYaEscritos { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (BytesYaEscritos == 0 && command.CommandText.Contains("\"AspNetUsers\""))
            {
                BytesYaEscritos = destino.Length;
                // El primer intento queda más largo que el segundo: sin recortar el destino, su cola seguiría en el zip.
                destino.Write(new byte[Relleno]);
                throw new TimeoutException("corte simulado");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class AlmacenVacio : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new FileNotFoundException(identificador);

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
