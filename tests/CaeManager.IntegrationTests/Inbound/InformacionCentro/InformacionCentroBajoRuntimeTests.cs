using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.InformacionCentro;

/// <summary>
/// B-29, PR 1: Información del Centro con acuse bajo <c>cae_app_runtime</c> con el contexto firmado. El Tenant TCE es el Tenant
/// propietario de documentos, versiones y acuses; el Tenant TEC lee y acusa por las funciones <c>SECURITY DEFINER</c> solo los
/// documentos de un Centro donde tiene hoy la lectura efectiva de un contrato de acceso (Participación vigente). Otro Tenant TEC
/// no ve ni acusa, y el Tenant TCE ve los acuses pero no puede escribirlos.
/// <para>
/// Las funciones nacen sin <c>EXECUTE</c> (sin consumidor): cada prueba que las usa lo concede al runtime solo en su propia base
/// (<see cref="FuncionesInboundSinConsumidorDePrueba"/>), y <see cref="Sin_consumidor_el_runtime_no_las_ejecuta"/> fija el
/// estado recién migrado.
/// </para>
/// </summary>
public class InformacionCentroBajoRuntimeTests : IAsyncLifetime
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

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Sin_consumidor_el_runtime_no_las_ejecuta()
    {
        foreach (var consulta in new[]
                 {
                     "SELECT * FROM public.app_inbound_tec_informacion_centro()",
                     $"SELECT * FROM public.app_inbound_tec_archivo_informacion_centro('{_versionNorte}')",
                     $"SELECT public.app_inbound_tec_acusar_informacion_centro('{_versionNorte}', 'Ana', 'Gerente')",
                 })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => ComoRuntimeAsync(_tec.Id, _usuarioTec, (c, t) => EjecutarAsync(c, t, consulta)));
            error.SqlState.Should().Be("42501", consulta);
        }
    }

    [Fact]
    public async Task Cada_Tenant_TEC_ve_solo_la_informacion_de_los_Centros_de_sus_contratos()
    {
        await ConcederAsync();

        var delTec = await ListarAsync(_tec.Id, _usuarioTec);
        delTec.Should().ContainSingle().Which.Should().Match<FilaInformacion>(f =>
            f.DocumentoId == _documentoNorte && f.VersionId == _versionNorte && f.TenantPropietarioId == _tce.Id
            && f.CentroId == _centroNorte && f.Centro == "Nave logística norte" && f.Modalidad == "Firmado" && f.Numero == 1
            && f.PlazoAcuseHasta == _hoy.AddDays(7) && f.AcusadoEnUtc == null);

        (await ListarAsync(_otroTec.Id, _usuarioOtroTec)).Select(f => f.DocumentoId).Should().Equal([_documentoSur],
            "el otro Tenant TEC solo participa en el contrato del Centro sur");
        (await ListarAsync(_tce.Id, _usuarioTce)).Should().BeEmpty("el Tenant TCE no es Empresa contratista de sus propios Centros");
    }

    [Fact]
    public async Task El_Tenant_TEC_acusa_con_nombre_y_cargo_y_el_acuse_es_del_Tenant_TCE()
    {
        await ConcederAsync();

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

    [Fact]
    public async Task El_acuse_de_un_Operador_CAE_externo_guarda_su_Tenant_de_origen()
    {
        await ConcederAsync();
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
        await ConcederAsync();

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
        await ConcederAsync();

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
        await ConcederAsync();
        await AcusarAsync(_tec.Id, _usuarioTec, _versionNorte, "Ana", "Gerente");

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
    }

    /// <summary>
    /// Dos Tenants TEC autorizados sobre el mismo Centro y la misma versión: cada uno ve solo su propio acuse. Si el listado
    /// perdiera el filtro del Tenant TEC en el <c>LEFT JOIN</c> de los acuses, el segundo vería el firmante del primero (o la
    /// versión saldría duplicada).
    /// </summary>
    [Fact]
    public async Task Dos_Tenants_TEC_de_la_misma_version_ven_cada_uno_solo_su_acuse()
    {
        await ConcederAsync();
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
        await ConcederAsync();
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
    }

    [Fact]
    public async Task Con_EXECUTE_y_sin_contexto_firmado_fallan_cerradas()
    {
        await ConcederAsync();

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

    private async Task ConcederAsync()
    {
        foreach (var firma in new[]
                 {
                     FuncionesInboundSinConsumidorDePrueba.InformacionCentroTec,
                     FuncionesInboundSinConsumidorDePrueba.ArchivoInformacionCentroTec,
                     FuncionesInboundSinConsumidorDePrueba.AcusarInformacionCentroTec,
                 })
        {
            await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, firma);
        }
    }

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
