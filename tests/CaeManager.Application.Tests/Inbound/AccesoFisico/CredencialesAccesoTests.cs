using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Comportamiento de los tres comandos de la credencial de acceso físico (AF-02) en el Tenant TCE: quién es acreditable
/// (evidencia y asignación individual confirmada en un contrato activo visible por la Asignación de Cartera), una sola Emitida
/// por Trabajador, regenerar sube la serie, revocar guarda el motivo cerrado y los choques de la base se responden sin
/// excepción. La denegación sin capacidad la cubre HandlersInboundDeniegaSinCapacidadTests y lo que la base garantiza
/// (RLS, índice único parcial, CHECK, privilegios), CredencialesAccesoBajoRuntimeTests.
/// </summary>
public class CredencialesAccesoTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly RepositorioFalso _repositorio = new();
    private readonly UnidadDeTrabajoFalsa _unidad;
    private readonly DescarteFalso _descarte = new();
    private readonly ContratoAcceso _contrato;

    public CredencialesAccesoTests()
    {
        _unidad = new UnidadDeTrabajoFalsa(_repositorio);
        _repositorio.ClienteEmpresarialVigente = (contratoId, _, _) =>
            _contratos.ListaContratos.SingleOrDefault(c => c.Id == contratoId
                && c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal == null)?.ClienteEmpresarialId;
        _contrato = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, _trabajador);
        _evidencias.Add(Evidencia(_contrato.Id, _trabajador, "Ana Pérez", "12345678Z"));
        _contratos.Evidencias = _evidencias;
        _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "12345678Z";
    }

    private EvidenciaInbound Evidencia(Guid contratoId, Guid trabajador, string nombre, string? documento) =>
        EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contratoId, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            new EvidenciaInbound.Sujeto(trabajador, nombre, documento), new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1),
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), Guid.NewGuid(), Ahora.UtcDateTime);

    /// <summary>El del alcance si lo memoiza (<see cref="AlcanceMemoizadoRevocableFalso"/>); si no, no hay nada que descartar.</summary>
    private static IInvalidadorAlcance Invalidador(IAlcanceDatosService? alcance) => alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte();

    private static AlcanceDatosServiceFalso Alcance(params Guid[] clientesVisibles) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: clientesVisibles);

    private EmitirCredencialCommandHandler Emitir(IAlcanceDatosService? alcance = null, Guid? usuario = null) =>
        new(_repositorio, _contratos, new EvidenciasFalsas(_evidencias, _contratos), alcance ?? Alcance(_cliente), Invalidador(alcance), new UsuarioFalso(usuario ?? _usuario),
            _unidad, _descarte, new RelojFijo(Ahora), new AutorizacionInboundQuePermite());

    private RegenerarCredencialCommandHandler Regenerar(IAlcanceDatosService? alcance = null) =>
        new(_repositorio, _contratos, new EvidenciasFalsas(_evidencias, _contratos), alcance ?? Alcance(_cliente), Invalidador(alcance), new UsuarioFalso(_usuario),
            _unidad, _descarte, new RelojFijo(Ahora.AddHours(1)), new AutorizacionInboundQuePermite());

    private RevocarCredencialCommandHandler Revocar(IAlcanceDatosService? alcance = null, DateTimeOffset? ahora = null) =>
        new(_repositorio, _contratos, new EvidenciasFalsas(_evidencias, _contratos), alcance ?? Alcance(_cliente), Invalidador(alcance), new UsuarioFalso(_usuario),
            _unidad, _descarte, new RelojFijo(ahora ?? Ahora.AddHours(2)), new AutorizacionInboundQuePermite());

    private EmitirCredencialCommand ComandoEmitir() => new(_tenantContratista, _trabajador);

    /// <summary>
    /// La versión vigente, la que la pantalla habría leído. La unidad de trabajo falsa la renueva al guardar una credencial que
    /// cambió, como <c>ConcurrenciaOptimistaInterceptor</c>: la versión de antes de un guardado es una versión anterior real.
    /// </summary>
    private Guid VersionDe(Guid credencialId) => _repositorio.Credenciales.Single(c => c.Id == credencialId).Version;

    private async Task<CredencialAcceso> EmitidaAsync()
    {
        var resultado = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();
        return _repositorio.Credenciales.Single(c => c.Id == resultado.Valor);
    }

    [Fact]
    public async Task Emitir_y_regenerar_exigen_asignacion_individual_y_revocar_sigue_disponible_tras_retirarla()
    {
        _contratos.AsignacionesIndividuales.Clear();
        (await Emitir().Handle(ComandoEmitir(), CancellationToken.None)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _repositorio.Credenciales.Should().BeEmpty();

        var asignacion = _contratos.SembrarAsignacion(_contrato, _tenantContratista, _trabajador);
        var credencial = await EmitidaAsync();
        asignacion.Retirar(_usuario, Ahora.UtcDateTime);

        (await Regenerar().Handle(new(credencial.Id, credencial.Version), CancellationToken.None)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        credencial.Serie.Should().Be(1);
        // Sin vigencia ni otros contratos en la base, solo el contrato sin terminar impide revocar.
        _repositorio.ClienteEmpresarialVigente = (_, _, _) => null;
        (await Revocar(new AlcanceDatosServiceFalso()).Handle(new(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version), default))
            .Error.Should().Be(CredencialAccesoErrores.NoEncontrada, "retirar la asignación no finaliza el contrato");
        (await Revocar().Handle(new(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, credencial.Version), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Con_la_evidencia_anterior_no_se_regenera_ni_se_emite_tras_revocar()
    {
        var anterior = await EmitidaAsync();
        _contratos.Credenciales = _repositorio.Credenciales;
        _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X";

        (await Regenerar().Handle(new(anterior.Id, anterior.Version), default)).Error.Should().Be(CredencialAccesoErrores.FaltaValidarDocumento);
        anterior.Serie.Should().Be(1);
        (await Revocar().Handle(new(anterior.Id, MotivoRevocacionCredencial.Otro, anterior.Version), default)).EsExitoso.Should().BeTrue();
        (await Emitir().Handle(ComandoEmitir(), default)).Error.Should().Be(CredencialAccesoErrores.FaltaValidarDocumento);
        _repositorio.Credenciales.Should().ContainSingle();

        _evidencias.Clear();
        _evidencias.Add(Evidencia(_contrato.Id, _trabajador, "Ana Pérez", "87654321\u00a0X"));
        (await EmitidaAsync()).Serie.Should().Be(2);
        _contratos.EvidenciasCotejadasAlGuardar.Last().Should().Be(_evidencias.Single().Id);
    }

    [Fact]
    public async Task Emitir_y_regenerar_eligen_la_ultima_aceptada_coincidente_aunque_se_revalide_despues_otro_documento()
    {
        var otro = ContratoDe(_cliente);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);
        var ultima = Evidencia(otro.Id, _trabajador, "Ana María Pérez", "12.345.678-Z");
        var distinta = Evidencia(_contrato.Id, _trabajador, "Ana Pérez", "87654321X");
        foreach (var evidencia in new[] { ultima, distinta })
        {
            evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _usuario, Ahora.UtcDateTime);
            evidencia.Validar(_usuario, Ahora.UtcDateTime.AddMinutes(evidencia == ultima ? 1 : 2));
            _evidencias.Add(evidencia);
        }

        var emitida = await EmitidaAsync();
        emitida.SujetoNombre.Should().Be(ultima.SujetoNombre);
        _contratos.EvidenciasCotejadasAlGuardar.Last().Should().Be(ultima.Id);
        (await Regenerar().Handle(new(emitida.Id, emitida.Version), default)).EsExitoso.Should().BeTrue();
        _contratos.EvidenciasCotejadasAlGuardar.Last().Should().Be(ultima.Id);
        (emitida.Serie, emitida.SujetoNombre).Should().Be((2, ultima.SujetoNombre));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_la_evidencia_aceptada_de_la_foto_no_se_guarda(bool rechazar)
    {
        _repositorio.ClienteEmpresarialVigente = (_, _, _) =>
        {
            if (rechazar)
                _evidencias.Single().Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _usuario, Ahora.UtcDateTime);
            else
                _evidencias.Clear();
            return _cliente;
        };

        (await Emitir().Handle(ComandoEmitir(), default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _unidad.Guardados.Should().Be(0);
        _repositorio.Credenciales.Should().BeEmpty();
    }

    [Fact]
    public async Task Emitir_crea_la_credencial_serie_uno_con_la_instantanea_de_la_evidencia_y_quien_la_emite()
    {
        var resultado = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var credencial = _repositorio.Credenciales.Should().ContainSingle().Subject;
        credencial.Id.Should().Be(resultado.Valor);
        (credencial.TenantOrigenId, credencial.TrabajadorOrigenId).Should().Be((_tenantContratista, _trabajador));
        (credencial.SujetoNombre, credencial.SujetoDocumentoIdentidad).Should().Be(("Ana Pérez", "12345678Z"));
        (credencial.Serie, credencial.Estado).Should().Be((1, EstadoCredencialAcceso.Emitida));
        credencial.EmitidaPorUsuarioId.Should().Be(_usuario);
        credencial.EmitidaEnUtc.Should().Be(Ahora.UtcDateTime);
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Emitir_pide_su_accion_de_auditoria_con_quien_emite_y_la_instantanea_enmascarada()
    {
        (await Emitir().Handle(ComandoEmitir(), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var credencial = _repositorio.Credenciales.Should().ContainSingle().Subject;
        ((CaeManager.Domain.Auditoria.IAccionAuditoriaAlta)credencial).AccionAuditoriaAlta
            .Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialEmitida, "O0-1: la emisión no es un «Creado» genérico");
        credencial.EmitidaPorUsuarioId.Should().Be(_usuario);
        ((CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria)credencial).PropiedadesSensiblesAuditoria.Should().BeEquivalentTo(
            [nameof(CredencialAcceso.SujetoNombre), nameof(CredencialAcceso.SujetoDocumentoIdentidad)],
            "el detalle de la fila de auditoría no lleva el nombre ni el documento del Trabajador en claro");
    }

    [Fact]
    public async Task Un_Trabajador_sin_evidencia_en_un_contrato_del_actor_no_se_encuentra()
    {
        var sinEvidencia = new EmitirCredencialCommand(_tenantContratista, Guid.NewGuid());
        var otroTenant = new EmitirCredencialCommand(Guid.NewGuid(), _trabajador);

        var a = await Emitir().Handle(sinEvidencia, CancellationToken.None);
        var b = await Emitir().Handle(otroTenant, CancellationToken.None);

        a.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        b.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _repositorio.Credenciales.Should().BeEmpty();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Un_actor_sin_cartera_sobre_el_Cliente_empresarial_del_contrato_no_ve_al_Trabajador()
    {
        var resultado = await Emitir(Alcance(Guid.NewGuid())).Handle(ComandoEmitir(), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada,
            "no distingue «no existe» de «no lo ves»: no revela qué Trabajadores hay en carteras ajenas");
        _repositorio.Credenciales.Should().BeEmpty();
    }

    /// <summary>
    /// La evidencia que acredita al Trabajador está en un contrato de un Cliente empresarial fuera de la cartera del actor, aunque
    /// este vea otro contrato del mismo Tenant TEC: el cruce evidencia-contrato visible es la autoridad, y sin él el actor
    /// controlaría credenciales de carteras ajenas.
    /// </summary>
    [Fact]
    public async Task Una_evidencia_en_un_contrato_fuera_de_la_cartera_no_acredita_aunque_el_actor_vea_otro_contrato_del_mismo_Tenant_TEC()
    {
        var clienteAjeno = Guid.NewGuid();
        var contratoAjeno = ContratoAcceso.Crear(clienteAjeno, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        contratoAjeno.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(contratoAjeno);
        var otroTrabajador = Guid.NewGuid();
        _contratos.SembrarAsignacion(contratoAjeno, _tenantContratista, otroTrabajador);
        _evidencias.Add(Evidencia(contratoAjeno.Id, otroTrabajador, "Luis Gómez", "11111111H"));
        var credencial = await EmitidaAsync();

        var emitir = await Emitir().Handle(new EmitirCredencialCommand(_tenantContratista, otroTrabajador), CancellationToken.None);
        var propia = _repositorio.Credenciales.Single();
        var ajena = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_tenantContratista, otroTrabajador, "Luis Gómez", "11111111H"), _usuario, Ahora.UtcDateTime, serieAnterior: null);
        _repositorio.Agregar(ajena);
        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(ajena.Id, VersionDe(ajena.Id)), CancellationToken.None);
        var revocar = await Revocar().Handle(
            new RevocarCredencialCommand(ajena.Id, MotivoRevocacionCredencial.Otro, VersionDe(ajena.Id)), CancellationToken.None);

        emitir.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        regenerar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        revocar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (ajena.Serie, ajena.Estado).Should().Be((1, EstadoCredencialAcceso.Emitida));
        propia.Should().BeSameAs(credencial);
    }

    [Fact]
    public async Task Una_evidencia_rechazada_no_acredita_ni_da_la_instantanea()
    {
        // La rechazada es la más reciente: sin el filtro por Aceptada, el orden por fecha la elegiría y no el azar de un Guid.
        _evidencias[0].Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide", _usuario, Ahora.UtcDateTime.AddHours(1));

        var sinOtra = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);
        _evidencias.Add(Evidencia(_contrato.Id, _trabajador, "Ana Pérez Correcta", "99999999R"));
        _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "99999999R";
        var conOtra = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);

        sinOtra.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        conOtra.EsExitoso.Should().BeTrue();
        _repositorio.Credenciales.Single().SujetoNombre.Should().Be("Ana Pérez Correcta");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Si_pierde_vigencia_entre_la_foto_y_el_bloqueo_no_se_emite_ni_se_regenera(bool regenerar, bool cerrar)
    {
        var credencial = regenerar ? await EmitidaAsync() : null;
        var guardados = _unidad.Guardados;
        _repositorio.ClienteEmpresarialVigente = (contrato, tenant, trabajador) =>
        {
            (contrato, tenant, trabajador).Should().Be((_contrato.Id, _tenantContratista, _trabajador));
            var asignacion = _contratos.AsignacionesIndividuales.Single();
            if (cerrar)
                _contrato.Finalizar(new DateOnly(2026, 11, 1));
            else
                asignacion.Retirar(_usuario, Ahora.UtcDateTime);
            return _contrato.FechaCierreReal is null && asignacion.EstaVigente ? _cliente : null;
        };

        Result resultado = credencial is null
            ? await Emitir().Handle(ComandoEmitir(), CancellationToken.None)
            : await Regenerar().Handle(new(credencial.Id, credencial.Version), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _unidad.Guardados.Should().Be(guardados);
        if (credencial is null)
            _repositorio.Credenciales.Should().BeEmpty();
        else
            credencial.Serie.Should().Be(1);
    }

    [Fact]
    public async Task Si_se_cierra_la_cartera_durante_la_espera_no_se_emite_con_la_cartera_memoizada()
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(Alcance(_cliente));
        _repositorio.ClienteEmpresarialVigente = (_, _, _) =>
        {
            alcance.Revocar();
            return _cliente;
        };

        var resultado = await Emitir(alcance).Handle(ComandoEmitir(), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _repositorio.Credenciales.Should().BeEmpty();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Solo_se_emite_para_un_contrato_Activo()
    {
        _contrato.Finalizar(new DateOnly(2026, 11, 1));

        var resultado = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _repositorio.Credenciales.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_usuario_actual_no_se_emite()
    {
        var resultado = await Emitir(usuario: Guid.Empty).Handle(ComandoEmitir(), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _repositorio.Credenciales.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_segunda_emision_con_otra_Emitida_responde_YaEmitida_sin_guardar()
    {
        await EmitidaAsync();
        _unidad.Guardados = 0;

        var resultado = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.YaEmitida);
        _repositorio.Credenciales.Should().ContainSingle();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Tras_revocar_se_puede_emitir_otra_con_la_serie_siguiente()
    {
        var primera = await EmitidaAsync();
        (await Revocar().Handle(new RevocarCredencialCommand(primera.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(primera.Id)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();

        var segunda = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);

        segunda.EsExitoso.Should().BeTrue();
        _repositorio.Credenciales.Should().HaveCount(2);
        _repositorio.Credenciales.Count(c => c.Estado == EstadoCredencialAcceso.Emitida).Should().Be(1,
            "el índice único parcial limita las Emitidas, no el histórico");
        _repositorio.Credenciales.Single(c => c.Id == segunda.Valor).Serie.Should().Be(2,
            "decisiones n.º 12 y 13: la credencial nueva no repite la serie de la revocada");
    }

    [Fact]
    public async Task Una_carrera_que_pierde_contra_el_indice_unico_parcial_responde_YaEmitida_y_descarta_lo_pendiente()
    {
        _unidad.ExcepcionAlGuardar = new DbUpdateException("duplicado", new ErrorDeBase("23505"));

        var resultado = await Emitir().Handle(ComandoEmitir(), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.YaEmitida);
        _descarte.Descartes.Should().Be(1);
    }

    [Fact]
    public async Task Un_error_de_base_que_no_es_de_unicidad_no_se_traga()
    {
        _unidad.ExcepcionAlGuardar = new DbUpdateException("otra cosa", new ErrorDeBase("23503"));

        var emitir = async () => await Emitir().Handle(ComandoEmitir(), CancellationToken.None);

        await emitir.Should().ThrowAsync<DbUpdateException>();
        _descarte.Descartes.Should().Be(0);
    }

    [Fact]
    public async Task Regenerar_sube_la_serie_y_trae_la_instantanea_al_dia()
    {
        var credencial = await EmitidaAsync();
        _evidencias.Clear();
        _evidencias.Add(Evidencia(_contrato.Id, _trabajador, "Ana María Pérez", "87654321X"));
        _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X";

        var resultado = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(2);
        (credencial.Serie, credencial.Estado).Should().Be((2, EstadoCredencialAcceso.Emitida));
        (credencial.SujetoNombre, credencial.SujetoDocumentoIdentidad).Should().Be(("Ana María Pérez", "87654321X"));
        credencial.RegeneradaPorUsuarioId.Should().Be(_usuario);
        credencial.RegeneradaEnUtc.Should().Be(Ahora.AddHours(1).UtcDateTime);
    }

    [Fact]
    public async Task Regenerar_una_credencial_inexistente_o_fuera_de_la_cartera_responde_no_encontrada()
    {
        var credencial = await EmitidaAsync();

        var inexistente = await Regenerar().Handle(new RegenerarCredencialCommand(Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);
        var ajena = await Regenerar(Alcance(Guid.NewGuid())).Handle(new RegenerarCredencialCommand(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);

        inexistente.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        ajena.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        credencial.Serie.Should().Be(1);
    }

    /// <summary>
    /// Una credencial de un Trabajador de otro Tenant TEC, sin evidencia en ningún contrato que el actor vea, que llegase al
    /// handler (aquí el repositorio falso la devuelve): conocer su Id no basta para regenerarla ni revocarla.
    ///
    /// <para>
    /// <b>Lo que este test no prueba.</b> Una credencial cuyo Tenant propietario es otro Tenant TCE para el <i>mismo</i>
    /// Trabajador del <i>mismo</i> Tenant TEC no se puede simular en Application sin falsear el doble: el handler no lee el
    /// Tenant propietario de la credencial y la evidencia del actor sí acredita a ese Trabajador, así que la denegación tendría
    /// que hacerla el repositorio falso. Esa barrera es el filtro global de EF y la RLS de <c>CredencialesAcceso</c>, y la
    /// prueban CredencialesAccesoBajoRuntimeTests (<c>Dos_Tenants_TCE_emiten_credencial_al_mismo_Trabajador_y_ninguno_ve_la_del_otro</c>
    /// y <c>El_id_del_token_de_una_credencial_del_Tenant_X_leido_desde_el_Tenant_Y_no_encuentra_fila</c>).
    /// </para>
    /// </summary>
    [Fact]
    public async Task Regenerar_y_revocar_una_credencial_de_un_Trabajador_sin_evidencia_visible_responden_no_encontrada_sin_tocarla()
    {
        var ajena = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(Guid.NewGuid(), Guid.NewGuid(), "Otra Persona", "00000000T"), Guid.NewGuid(), Ahora.UtcDateTime, null);
        _repositorio.Agregar(ajena);

        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(ajena.Id, VersionDe(ajena.Id)), CancellationToken.None);
        var revocar = await Revocar().Handle(new RevocarCredencialCommand(ajena.Id, MotivoRevocacionCredencial.Otro, VersionDe(ajena.Id)), CancellationToken.None);

        regenerar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        revocar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (ajena.Serie, ajena.Estado).Should().Be((1, EstadoCredencialAcceso.Emitida));
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Una_credencial_revocada_no_se_regenera()
    {
        var credencial = await EmitidaAsync();
        credencial.Revocar(MotivoRevocacionCredencial.UsoIndebido, _usuario, Ahora.UtcDateTime);

        var resultado = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.EstadoNoAdmite);
        credencial.Serie.Should().Be(1);
    }

    [Fact]
    public async Task La_revision_por_fin_exige_el_contrato_terminado_y_conserva_el_carne_si_aparece_otro_contrato()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var credencial = await EmitidaAsync();
        var orden = new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version)
        {
            ContratoFinalizadoId = _contrato.Id
        };
        var handler = Revocar(new AlcanceDatosServiceFalso());
        (await handler.Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        (await Revocar(Alcance(_cliente)).Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            (await handler.Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (await handler.Handle(orden with { ContratoFinalizadoId = Guid.NewGuid() }, default))
            .Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        var perdida = orden with { Motivo = MotivoRevocacionCredencial.PerdidaOExtravio };
        new RevocarCredencialCommandValidator().Validate(perdida).IsValid.Should().BeFalse();
        (await handler.Handle(perdida, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);

        var otro = ContratoDe(_cliente);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);
        _evidencias.Add(Evidencia(otro.Id, _trabajador, "Ana Pérez", "12345678Z"));
        (await handler.Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        _unidad.Guardados.Should().Be(1);
        otro.Finalizar(new DateOnly(2026, 11, 2));
        _repositorio.ClienteEmpresarialVigente = (_, _, _) => null;
        _repositorio.OtrosContratosAsignados = [Guid.NewGuid()];
        (await handler.Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _repositorio.OtrosContratosAsignados = [];
        (await handler.Handle(orden, default)).EsExitoso.Should().BeTrue();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
        credencial.RevocadaPorUsuarioId.Should().Be(_usuario);
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_revoca_por_fin_solo_quien_ya_lo_veia()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var credencial = await EmitidaAsync();
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        _repositorio.ClienteEmpresarialVigente = (_, _, _) => null;
        var orden = new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version)
        {
            ContratoFinalizadoId = _contrato.Id
        };
        (await Revocar(Alcance(_cliente)).Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada, "el Centro está vigente y no lo ve");
        _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        (await Revocar(Alcance(Guid.NewGuid())).Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada, "es de otro Cliente empresarial");
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            (await Revocar(Alcance(_cliente)).Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);

        (await Revocar(Alcance(_cliente)).Handle(orden, default)).EsExitoso.Should().BeTrue();

        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
    }

    [Fact]
    public async Task El_fin_sin_identificador_exige_un_contrato_finalizado_visible_y_comprueba_los_demas_bajo_bloqueo()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var credencial = await EmitidaAsync();
        var orden = new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version);
        var handler = Revocar(new AlcanceDatosServiceFalso());
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        _repositorio.ClienteEmpresarialVigente = (_, _, _) => null;

        _repositorio.OtrosContratosAsignados = [Guid.NewGuid()];
        (await handler.Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (credencial.Estado, _unidad.Guardados).Should().Be((EstadoCredencialAcceso.Emitida, 1));

        _repositorio.OtrosContratosAsignados = [];
        (await Revocar(Alcance(_cliente)).Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (await handler.Handle(orden, default)).EsExitoso.Should().BeTrue();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
    }

    /// <summary>
    /// Un Activo con cierre real lo deja la versión anterior durante el relevo azul/verde, y da acceso hasta ese día, inclusive
    /// (CredencialesTecBajoRuntimeTests.Un_Activo_con_cierre_real_da_acceso_hasta_ese_dia_inclusive_en_las_dos_lecturas).
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    public async Task El_dia_del_cierre_real_de_un_Activo_todavia_no_es_el_fin_de_la_relacion(int dias, bool revoca)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var credencial = await EmitidaAsync();
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!
            .SetValue(_contrato, new DateOnly(2026, 11, 18).AddDays(dias));

        var resultado = await Revocar(new AlcanceDatosServiceFalso()).Handle(
            new(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version) { ContratoFinalizadoId = _contrato.Id }, default);

        resultado.EsExitoso.Should().Be(revoca);
        credencial.Estado.Should().Be(revoca ? EstadoCredencialAcceso.Revocada : EstadoCredencialAcceso.Emitida);
    }

    [Fact]
    public async Task Perder_el_alcance_mientras_se_espera_el_bloqueo_impide_revocar_por_fin()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var credencial = await EmitidaAsync();
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        _repositorio.DuranteLaEspera = alcance.Revocar;

        var resultado = await Revocar(alcance).Handle(
            new(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version) { ContratoFinalizadoId = _contrato.Id }, default);

        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        _repositorio.BloqueosDeTodoElTenantTec.Last().Should().BeTrue("llegó a esperar el bloqueo, con todos los contratos del Tenant TEC");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_la_espera_cruza_la_medianoche_no_revoca_y_pide_repetir(bool cruza)
    {
        var reloj = new RelojMovil { Ahora = new(2026, 11, 18, 22, 59, 0, TimeSpan.Zero) };
        using var delFlujo = DiaDeNegocio.FijarRelojEnEsteFlujo(reloj);
        var credencial = await EmitidaAsync();
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        _repositorio.DuranteLaEspera = () => reloj.Ahora = reloj.Ahora.AddSeconds(cruza ? 60 : 59);

        var resultado = await Revocar(new AlcanceDatosServiceFalso()).Handle(
            new(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version) { ContratoFinalizadoId = _contrato.Id }, default);

        if (cruza)
            resultado.Error.Should().Be(CredencialAccesoErrores.Conflicto);
        else
            resultado.EsExitoso.Should().BeTrue();
        credencial.Estado.Should().Be(cruza ? EstadoCredencialAcceso.Emitida : EstadoCredencialAcceso.Revocada);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Si_la_base_esta_en_otro_dia_que_la_aplicacion_no_revoca_por_fin(int desfase)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var credencial = await EmitidaAsync();
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        _repositorio.DesfaseDeLaBase = desfase;
        var orden = new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, credencial.Version);
        var handler = Revocar(new AlcanceDatosServiceFalso());

        (await handler.Handle(orden, default)).Error.Should().Be(CredencialAccesoErrores.Conflicto);
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);

        _repositorio.DesfaseDeLaBase = 0;
        (await handler.Handle(orden, default)).EsExitoso.Should().BeTrue("control: en el mismo día se revoca");
    }

    [Fact]
    public async Task Emitir_y_regenerar_no_bloquean_los_demas_contratos_del_Tenant_TEC()
    {
        var credencial = await EmitidaAsync();
        (await Regenerar().Handle(new(credencial.Id, VersionDe(credencial.Id)), default)).EsExitoso.Should().BeTrue();

        _repositorio.BloqueosDeTodoElTenantTec.Should().Equal(false, false);
    }

    [Fact]
    public async Task Regenerar_exige_un_contrato_Activo_pero_revocar_no()
    {
        var credencial = await EmitidaAsync();
        _contrato.Finalizar(new DateOnly(2026, 11, 1));

        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);
        var revocar = await Revocar().Handle(new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(credencial.Id)), CancellationToken.None);

        regenerar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        revocar.EsExitoso.Should().BeTrue("el carné sigue en el bolsillo del Trabajador cuando el contrato acaba");
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
    }

    [Fact]
    public async Task Revocar_guarda_el_motivo_cerrado_quien_y_cuando()
    {
        var credencial = await EmitidaAsync();

        var resultado = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.UsoIndebido, VersionDe(credencial.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
        credencial.MotivoRevocacion.Should().Be(MotivoRevocacionCredencial.UsoIndebido);
        credencial.RevocadaPorUsuarioId.Should().Be(_usuario);
        credencial.RevocadaEnUtc.Should().Be(Ahora.AddHours(2).UtcDateTime);
    }

    /// <summary>
    /// Un carné perdido se revoca siempre: si el reloj del servidor retrocedió tras emitir la serie vigente, la revocación
    /// no falla ni deja la serie emitida; se fecha en el instante de la emisión, nunca antes.
    /// </summary>
    [Fact]
    public async Task Revocar_por_perdida_con_el_reloj_atrasado_revoca_y_fecha_en_la_emision()
    {
        var credencial = await EmitidaAsync();

        var resultado = await Revocar(ahora: Ahora.AddMinutes(-5)).Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(credencial.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
        credencial.MotivoRevocacion.Should().Be(MotivoRevocacionCredencial.PerdidaOExtravio);
        credencial.RevocadaEnUtc.Should().Be(Ahora.UtcDateTime);
    }

    /// <summary>Decisiones n.º 12 y 13: un carné perdido se revoca y se emite uno nuevo con otra serie, nunca la de uno anterior.</summary>
    [Fact]
    public async Task Tras_revocar_la_emision_siguiente_es_otra_fila_con_la_serie_siguiente()
    {
        var primera = await EmitidaAsync();
        primera.Serie.Should().Be(1, "la primera credencial del Trabajador en el Tenant TCE");
        (await Revocar().Handle(new RevocarCredencialCommand(primera.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(primera.Id)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();

        var segunda = await EmitidaAsync();

        segunda.Id.Should().NotBe(primera.Id);
        segunda.Serie.Should().Be(2);
    }

    [Fact]
    public async Task Tras_regenerar_y_revocar_la_emision_siguiente_supera_la_serie_mas_alta()
    {
        var primera = await EmitidaAsync();
        (await Regenerar().Handle(new RegenerarCredencialCommand(primera.Id, VersionDe(primera.Id)), CancellationToken.None)).Valor.Should().Be(2);
        await Revocar().Handle(new RevocarCredencialCommand(primera.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(primera.Id)), CancellationToken.None);

        var segunda = await EmitidaAsync();

        segunda.Serie.Should().Be(3, "la serie 2 la llevó el carné perdido");
    }

    [Fact]
    public async Task Revocar_dos_veces_o_fuera_de_la_cartera_no_cambia_nada()
    {
        var credencial = await EmitidaAsync();
        var ajena = await Revocar(Alcance(Guid.NewGuid())).Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.Otro, VersionDe(credencial.Id)), CancellationToken.None);
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Emitida);
        await Revocar().Handle(new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(credencial.Id)), CancellationToken.None);

        var repetida = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.UsoIndebido, VersionDe(credencial.Id)), CancellationToken.None);

        ajena.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        repetida.Error.Should().Be(CredencialAccesoErrores.EstadoNoAdmite);
        credencial.MotivoRevocacion.Should().Be(MotivoRevocacionCredencial.PerdidaOExtravio, "la segunda revocación no pisa el motivo");
    }

    // ------------------------------------------------------------ R4-01: la cartera que sostiene la credencial

    private ContratoAcceso ContratoDe(Guid cliente)
    {
        var contrato = ContratoAcceso.Crear(cliente, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    /// <summary>
    /// La Gestora CAE B, con la cartera del Cliente empresarial Y, emite la credencial del Trabajador desde su contrato C2 (activo,
    /// asignación confirmada, evidencia Aceptada). El Trabajador también tiene evidencia en C1 (<c>_contrato</c>, Cliente
    /// empresarial X), que el actor A sí ve.
    /// </summary>
    private async Task<(CredencialAcceso Credencial, Guid ClienteY)> EmitidaDesdeOtraCarteraAsync()
    {
        var clienteY = Guid.NewGuid();
        var c2 = ContratoDe(clienteY);
        _contratos.SembrarAsignacion(c2, _tenantContratista, _trabajador);
        _evidencias.Add(Evidencia(c2.Id, _trabajador, "Ana Pérez", "12345678Z"));
        var emitida = await Emitir(Alcance(clienteY)).Handle(ComandoEmitir(), CancellationToken.None);
        emitida.EsExitoso.Should().BeTrue();
        return (_repositorio.Credenciales.Single(c => c.Id == emitida.Valor), clienteY);
    }

    /// <summary>
    /// Hallazgo R4-01. A (cartera del Cliente empresarial X) ve al Trabajador por C1, pero C1 ya no sostiene la credencial: su
    /// evidencia está rechazada, el contrato ha acabado o la asignación individual está retirada. La sostiene C2, de la cartera de
    /// B. Regenerar y revocar responden NoEncontrada sin escribir nada; con la regla anterior (cualquier evidencia en un contrato
    /// visible) A revocaba en los tres casos. Control: B, con la cartera que la sostiene, sí revoca.
    /// </summary>
    [Theory]
    [InlineData("evidencia rechazada")]
    [InlineData("contrato finalizado")]
    [InlineData("asignación retirada")]
    public async Task Fuera_de_la_cartera_que_sostiene_la_credencial_no_se_regenera_ni_se_revoca(string comoVeA)
    {
        var (credencial, clienteY) = await EmitidaDesdeOtraCarteraAsync();
        switch (comoVeA)
        {
            case "evidencia rechazada":
                _evidencias.Single(e => e.ContratoAccesoId == _contrato.Id).Rechazar(
                    CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide", _usuario, Ahora.UtcDateTime);
                break;
            case "contrato finalizado":
                _contrato.Finalizar(new DateOnly(2026, 11, 1));
                break;
            default:
                _contratos.AsignacionesIndividuales.Single(a => a.ContratoAccesoId == _contrato.Id).Retirar(_usuario, Ahora.UtcDateTime);
                break;
        }

        var antes = Instantanea(credencial);
        var guardadosAntes = _unidad.Guardados;

        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);
        var revocar = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(credencial.Id)), CancellationToken.None);

        regenerar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        revocar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada, "ver al Trabajador por otro contrato no basta");
        Instantanea(credencial).Should().Be(antes, "nada cambia en la credencial");
        _unidad.Guardados.Should().Be(guardadosAntes, "no se guarda nada");
        _descarte.Descartes.Should().Be(0);

        var control = await Revocar(Alcance(clienteY)).Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(credencial.Id)), CancellationToken.None);
        control.EsExitoso.Should().BeTrue("control: la cartera que la sostiene sí revoca");
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
    }

    [Fact]
    public async Task Con_un_solo_contrato_visible_de_dos_se_puede_revocar_con_traza_pero_no_regenerar()
    {
        var (credencial, _) = await EmitidaDesdeOtraCarteraAsync();
        var version = credencial.Version;

        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, version), CancellationToken.None);
        regenerar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        _unidad.Guardados.Should().Be(1);
        var revocar = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.Otro, version), CancellationToken.None);

        revocar.EsExitoso.Should().BeTrue();
        (credencial.Serie, credencial.Estado, credencial.RevocadaPorUsuarioId).Should().Be((1, EstadoCredencialAcceso.Revocada, (Guid?)_usuario));
        ((CaeManager.Domain.Auditoria.IAccionAuditoriaPropia)credencial).ConsumirAccionAuditoria()
            .Should().Be(CaeManager.Domain.Auditoria.RegistroAuditoria.AccionCredencialRevocada);
    }

    [Fact]
    public async Task Con_los_dos_contratos_visibles_se_puede_regenerar()
    {
        var (credencial, clienteY) = await EmitidaDesdeOtraCarteraAsync();
        _repositorio.ClienteEmpresarialVigente = (id, _, _) =>
        {
            _repositorio.OtrosContratosAsignados = [_contratos.ListaContratos.Single(c => c.Id != id).Id];
            return _contratos.ListaContratos.Single(c => c.Id == id).ClienteEmpresarialId;
        };

        var resultado = await Regenerar(Alcance(_cliente, clienteY)).Handle(new(credencial.Id, credencial.Version), CancellationToken.None);

        resultado.Valor.Should().Be(2);
    }

    /// <summary>
    /// A-4 (DECISION_LOG 2026-12-12), Centro dado de baja antes de la operación: su contrato ya no permite emitir ni regenerar,
    /// y no se escribe nada. Revocar no cambia: el contrato sigue contando como el que sostiene la credencial.
    /// </summary>
    [Fact]
    public async Task Con_el_Centro_dado_de_baja_no_se_emite_ni_se_regenera_y_revocar_sigue_disponible()
    {
        _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        (await Emitir().Handle(ComandoEmitir(), CancellationToken.None)).Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (_repositorio.Credenciales.Count, _unidad.Guardados).Should().Be((0, 0));

        _contratos.CentrosDeBaja.Clear();
        var credencial = await EmitidaAsync();
        _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        var regenerar = await Regenerar().Handle(new(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);

        regenerar.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (credencial.Serie, _unidad.Guardados).Should().Be((1, 1));
        (await Revocar().Handle(new(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(credencial.Id)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// A-4 con dos contratos: si el Centro del contrato de otra cartera se da de baja, ese contrato sigue exigiendo alcance para
    /// regenerar (todos los que la sostienen), aunque ya no baste por sí solo para emitir. Control: con los dos visibles, sí.
    /// </summary>
    [Fact]
    public async Task Un_contrato_de_otra_cartera_con_el_Centro_de_baja_sigue_exigiendo_alcance_para_regenerar()
    {
        var credencial = await EmitidaAsync();
        var clienteY = Guid.NewGuid();
        var c2 = ContratoDe(clienteY);
        _contratos.SembrarAsignacion(c2, _tenantContratista, _trabajador);
        _evidencias.Add(Evidencia(c2.Id, _trabajador, "Ana Pérez", "12345678Z"));
        _contratos.CentrosDeBaja.Add(c2.CentroId);

        var sinAlcance = await Regenerar().Handle(new(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);
        sinAlcance.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        credencial.Serie.Should().Be(1);

        _repositorio.OtrosContratosAsignados = [c2.Id];
        var control = await Regenerar(Alcance(_cliente, clienteY)).Handle(new(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);
        control.Valor.Should().Be(2, "control: con los dos contratos visibles se regenera desde el del Centro vigente");
    }

    [Fact]
    public async Task Si_durante_la_espera_otro_contrato_no_visible_empieza_a_sostener_la_credencial_no_se_regenera()
    {
        var credencial = await EmitidaAsync();
        var otro = ContratoDe(Guid.NewGuid());
        _evidencias.Add(Evidencia(otro.Id, _trabajador, "Ana Pérez", "12345678Z"));
        _repositorio.ClienteEmpresarialVigente = (_, _, _) =>
        {
            _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);
            _repositorio.OtrosContratosAsignados = [otro.Id];
            return _cliente;
        };

        var resultado = await Regenerar().Handle(new(credencial.Id, credencial.Version), CancellationToken.None);

        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (credencial.Serie, _unidad.Guardados).Should().Be((1, 1));
    }

    /// <summary>
    /// Sin ningún contrato que la sostenga (el de la emisión acabó), revocar sigue disponible para la cartera del contrato que la
    /// sostuvo, el de la evidencia Aceptada. Una cartera que solo ve al Trabajador por una evidencia rechazada no revoca.
    /// </summary>
    [Fact]
    public async Task Sin_contrato_que_la_sostenga_revoca_la_cartera_con_evidencia_Aceptada_y_no_la_que_solo_la_tiene_rechazada()
    {
        var credencial = await EmitidaAsync();
        _contrato.Finalizar(new DateOnly(2026, 11, 1));
        var clienteZ = Guid.NewGuid();
        var c3 = ContratoDe(clienteZ);
        var rechazada = Evidencia(c3.Id, _trabajador, "Ana Pérez", "12345678Z");
        rechazada.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide", _usuario, Ahora.UtcDateTime);
        _evidencias.Add(rechazada);
        var guardadosAntes = _unidad.Guardados;

        var conRechazada = await Revocar(Alcance(clienteZ)).Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.Otro, VersionDe(credencial.Id)), CancellationToken.None);
        conRechazada.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        (credencial.Estado, _unidad.Guardados).Should().Be((EstadoCredencialAcceso.Emitida, guardadosAntes));

        var conAceptada = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, VersionDe(credencial.Id)), CancellationToken.None);
        conAceptada.EsExitoso.Should().BeTrue();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
    }

    /// <summary>
    /// Revisión de Codex de la #447: decidir si algún contrato sostiene la credencial combina asignaciones, contratos y
    /// evidencias, y leídas en momentos distintos podrían mezclar el antes y el después de un relevo entre contratos. Emitir,
    /// regenerar y revocar hacen todas esas lecturas dentro de la instantánea de lectura del contexto (REPEATABLE READ en
    /// PostgreSQL). El doble no reproduce el aislamiento: comprueba que ninguna lectura de asignaciones o de contratos queda
    /// fuera de una instantánea, que es lo que la garantía necesita.
    /// </summary>
    [Fact]
    public async Task Emitir_regenerar_y_revocar_leen_asignaciones_y_contratos_dentro_de_una_instantanea()
    {
        var credencial = await EmitidaAsync();
        (await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        var antesDeRevocar = _contratos.InstantaneasAbiertas;
        (await Revocar().Handle(
                new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.Otro, VersionDe(credencial.Id)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();

        _contratos.InstantaneasAbiertas.Should().BeGreaterThan(antesDeRevocar, "revocar decide dentro de una instantánea");
        _contratos.LecturasFueraDeInstantanea.Should().Be(0, "la selección de contratos, asignaciones y evidencias comparte la foto");
        _contratos.EvidenciasCotejadasAlGuardar.Should().Equal(_evidencias.Single().Id, _evidencias.Single().Id);
    }

    /// <summary>
    /// Revisión Codex, ronda 2 de la #447: si la estrategia de ejecución reintenta la instantánea, el segundo intento no decide
    /// con la cartera memoizada en el primero. El alcance es el del circuito (memoizado hasta que alguien lo invalida) y la
    /// Asignación de Cartera del Gestor CAE se cierra entre los dos intentos: emitir, regenerar y revocar responden NoEncontrada
    /// sin escribir. Sin descartar el alcance al empezar cada intento, el segundo autorizaba con la lista del primero. Control:
    /// con la cartera intacta entre los intentos, el mismo reintento escribe.
    /// </summary>
    [Theory]
    [InlineData("emitir", true)]
    [InlineData("regenerar", true)]
    [InlineData("revocar", true)]
    [InlineData("emitir", false)]
    [InlineData("regenerar", false)]
    [InlineData("revocar", false)]
    public async Task Un_reintento_de_la_instantanea_decide_con_la_cartera_vigente_y_no_con_la_memoizada(string accion, bool cerrarCarteraEntreIntentos)
    {
        var credencial = accion == "emitir" ? null : await EmitidaAsync();
        var alcance = new AlcanceMemoizadoRevocableFalso(Alcance(_cliente));
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEquivalentTo(new[] { _cliente }, "el circuito ya tenía memoizada la cartera");
        var guardadosAntes = _unidad.Guardados;
        var serieAntes = credencial?.Serie;
        _contratos.EntreIntentos = cerrarCarteraEntreIntentos ? alcance.Revocar : (Action)(() => { });
        var instantaneasAntes = _contratos.InstantaneasAbiertas;

        Result resultado = accion switch
        {
            "emitir" => await Emitir(alcance).Handle(ComandoEmitir(), CancellationToken.None),
            "regenerar" => await Regenerar(alcance).Handle(new RegenerarCredencialCommand(credencial!.Id, VersionDe(credencial.Id)), CancellationToken.None),
            _ => await Revocar(alcance).Handle(
                new RevocarCredencialCommand(credencial!.Id, MotivoRevocacionCredencial.Otro, VersionDe(credencial.Id)), CancellationToken.None),
        };

        _contratos.EntreIntentos.Should().BeNull("el doble simuló el reintento");
        _contratos.InstantaneasAbiertas.Should().BeGreaterThan(instantaneasAntes);
        if (cerrarCarteraEntreIntentos)
        {
            resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada, "en el segundo intento la Asignación de Cartera ya está cerrada");
            _unidad.Guardados.Should().Be(guardadosAntes, "no se guarda nada");
            if (credencial is null)
                _repositorio.Credenciales.Should().BeEmpty();
            else
                (credencial.Estado, credencial.Serie).Should().Be((EstadoCredencialAcceso.Emitida, serieAntes!.Value));
        }
        else
        {
            resultado.EsExitoso.Should().BeTrue("control: con la cartera intacta, el reintento escribe");
        }
    }

    [Fact]
    public async Task Un_choque_de_version_al_regenerar_o_revocar_responde_Conflicto_y_descarta_lo_pendiente()
    {
        var credencial = await EmitidaAsync();
        _unidad.ExcepcionAlGuardar = new DbUpdateConcurrencyException("versión");

        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, VersionDe(credencial.Id)), CancellationToken.None);
        var revocar = await Revocar().Handle(new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.Otro, VersionDe(credencial.Id)), CancellationToken.None);

        regenerar.Error.Should().Be(CredencialAccesoErrores.Conflicto);
        revocar.Error.Should().Be(CredencialAccesoErrores.Conflicto);
        _descarte.Descartes.Should().Be(2);
    }

    /// <summary>
    /// El diálogo vio la serie 1 y, antes de confirmar, otra persona la regeneró (la versión cambió): la confirmación no actúa
    /// sobre una serie que el actor no vio. La versión obsoleta es la anterior real de la misma credencial, la que se vio antes
    /// de la regeneración. Responde Conflicto sin escribir nada: ni la entidad cambia ni se guarda ni se descarta.
    /// </summary>
    [Fact]
    public async Task Regenerar_o_revocar_con_la_version_de_una_lectura_anterior_responde_Conflicto_sin_escribir()
    {
        var (credencial, obsoleta) = await RegeneradaPorOtraPersonaAsync();
        var antes = Instantanea(credencial);
        var guardadosAntes = _unidad.Guardados;

        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, obsoleta), CancellationToken.None);
        var revocar = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, obsoleta), CancellationToken.None);

        regenerar.Error.Should().Be(CredencialAccesoErrores.Conflicto);
        revocar.Error.Should().Be(CredencialAccesoErrores.Conflicto);
        Instantanea(credencial).Should().Be(antes, "un conflicto no toca la credencial");
        (credencial.Serie, credencial.Estado, credencial.MotivoRevocacion).Should().Be((2, EstadoCredencialAcceso.Emitida, (MotivoRevocacionCredencial?)null));
        _unidad.Guardados.Should().Be(guardadosAntes, "un conflicto no llega a guardar");
        _descarte.Descartes.Should().Be(0);
    }

    /// <summary>
    /// Revisión Codex de la PR #436, ronda 2: la visibilidad va antes que la versión. Una credencial fuera de la Asignación de
    /// Cartera del actor, confirmada con una versión obsoleta (la anterior real de esa credencial), responde NoEncontrada y no
    /// Conflicto: «Conflicto» revelaría que existe. El control (la misma versión dentro de la cartera responde Conflicto) hace que
    /// el test falle si la comprobación de versión se adelantara a la de visibilidad.
    /// </summary>
    [Fact]
    public async Task Regenerar_fuera_de_la_cartera_con_una_version_obsoleta_responde_no_encontrada_sin_escribir()
    {
        var (credencial, obsoleta) = await RegeneradaPorOtraPersonaAsync();
        var antes = Instantanea(credencial);
        var guardadosAntes = _unidad.Guardados;

        var ajena = await Regenerar(Alcance(Guid.NewGuid())).Handle(new RegenerarCredencialCommand(credencial.Id, obsoleta), CancellationToken.None);
        var control = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, obsoleta), CancellationToken.None);

        ajena.Error.Should().Be(CredencialAccesoErrores.NoEncontrada, "fuera de la cartera no se distingue de «no existe»");
        control.Error.Should().Be(CredencialAccesoErrores.Conflicto, "control: dentro de la cartera esa versión es conflicto");
        Instantanea(credencial).Should().Be(antes);
        _unidad.Guardados.Should().Be(guardadosAntes);
        _descarte.Descartes.Should().Be(0);
    }

    /// <inheritdoc cref="Regenerar_fuera_de_la_cartera_con_una_version_obsoleta_responde_no_encontrada_sin_escribir"/>
    [Fact]
    public async Task Revocar_fuera_de_la_cartera_con_una_version_obsoleta_responde_no_encontrada_sin_escribir()
    {
        var (credencial, obsoleta) = await RegeneradaPorOtraPersonaAsync();
        var antes = Instantanea(credencial);
        var guardadosAntes = _unidad.Guardados;

        var ajena = await Revocar(Alcance(Guid.NewGuid())).Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.UsoIndebido, obsoleta), CancellationToken.None);
        var control = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.UsoIndebido, obsoleta), CancellationToken.None);

        ajena.Error.Should().Be(CredencialAccesoErrores.NoEncontrada, "fuera de la cartera no se distingue de «no existe»");
        control.Error.Should().Be(CredencialAccesoErrores.Conflicto, "control: dentro de la cartera esa versión es conflicto");
        Instantanea(credencial).Should().Be(antes);
        (credencial.Estado, credencial.MotivoRevocacion).Should().Be((EstadoCredencialAcceso.Emitida, (MotivoRevocacionCredencial?)null));
        _unidad.Guardados.Should().Be(guardadosAntes);
        _descarte.Descartes.Should().Be(0);
    }

    /// <summary>
    /// Emite la credencial (serie 1), guarda la versión que habría visto un diálogo y la regenera «otra persona» por el Command:
    /// la unidad de trabajo falsa renueva la versión al guardar. Devuelve la credencial (serie 2) y esa versión anterior real.
    /// </summary>
    private async Task<(CredencialAcceso Credencial, Guid VersionAnterior)> RegeneradaPorOtraPersonaAsync()
    {
        var credencial = await EmitidaAsync();
        var vista = credencial.Version;
        (await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, vista), CancellationToken.None)).Valor.Should().Be(2);
        credencial.Version.Should().NotBe(vista, "el guardado renovó la versión, como el interceptor");
        return (credencial, vista);
    }

    private static object Instantanea(CredencialAcceso c) =>
        (c.Version, c.Serie, c.Estado, c.SujetoNombre, c.SujetoDocumentoIdentidad, c.RegeneradaEnUtc, c.RegeneradaPorUsuarioId,
            c.MotivoRevocacion, c.RevocadaEnUtc, c.RevocadaPorUsuarioId);

    /// <summary>
    /// <see cref="ConcurrenciaOptimista.Verificar"/> trata <see cref="Guid.Empty"/> como «sin comprobación»: aquí no. El validador
    /// lo frena y, si un llamador lo saltara, el handler también responde Conflicto sin escribir.
    /// </summary>
    [Fact]
    public async Task Una_version_vacia_no_pasa_la_validacion_ni_el_handler()
    {
        var credencial = await EmitidaAsync();
        var guardadosAntes = _unidad.Guardados;

        new RegenerarCredencialCommandValidator().Validate(new RegenerarCredencialCommand(credencial.Id, Guid.Empty))
            .IsValid.Should().BeFalse();
        new RevocarCredencialCommandValidator()
            .Validate(new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.Otro, Guid.Empty))
            .IsValid.Should().BeFalse();

        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, Guid.Empty), CancellationToken.None);
        var revocar = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.Otro, Guid.Empty), CancellationToken.None);

        regenerar.Error.Should().Be(CredencialAccesoErrores.Conflicto);
        revocar.Error.Should().Be(CredencialAccesoErrores.Conflicto);
        (credencial.Serie, credencial.Estado).Should().Be((1, EstadoCredencialAcceso.Emitida));
        _unidad.Guardados.Should().Be(guardadosAntes);
    }

    [Fact]
    public async Task Con_la_version_vigente_regenerar_y_luego_revocar_escriben()
    {
        var credencial = await EmitidaAsync();
        var guardadosAntes = _unidad.Guardados;

        new RegenerarCredencialCommandValidator().Validate(new RegenerarCredencialCommand(credencial.Id, credencial.Version))
            .IsValid.Should().BeTrue();
        var regenerar = await Regenerar().Handle(new RegenerarCredencialCommand(credencial.Id, credencial.Version), CancellationToken.None);
        var revocar = await Revocar().Handle(
            new RevocarCredencialCommand(credencial.Id, MotivoRevocacionCredencial.UsoIndebido, credencial.Version), CancellationToken.None);

        regenerar.Valor.Should().Be(2);
        revocar.EsExitoso.Should().BeTrue();
        credencial.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
        _unidad.Guardados.Should().Be(guardadosAntes + 2);
    }

    [Fact]
    public async Task El_motivo_fuera_del_enum_cerrado_no_pasa_la_validacion()
    {
        var validador = new RevocarCredencialCommandValidator();

        validador.Validate(new RevocarCredencialCommand(Guid.NewGuid(), (MotivoRevocacionCredencial)99, Guid.NewGuid())).IsValid.Should().BeFalse();
        validador.Validate(new RevocarCredencialCommand(Guid.NewGuid(), MotivoRevocacionCredencial.Otro, Guid.NewGuid())).IsValid.Should().BeTrue();
        new EmitirCredencialCommandValidator().Validate(new EmitirCredencialCommand(Guid.Empty, Guid.NewGuid())).IsValid.Should().BeFalse();
        await Task.CompletedTask;
    }

    private sealed class ErrorDeBase(string sqlState) : System.Data.Common.DbException("error de base")
    {
        public override string? SqlState { get; } = sqlState;
    }

    /// <summary>
    /// Como <c>ConcurrenciaOptimistaInterceptor</c>: al guardar, la credencial que cambió desde el guardado anterior (serie, estado
    /// o trazas de regenerar y revocar) recibe una versión nueva; la recién emitida conserva la del constructor.
    /// </summary>
    private sealed class UnidadDeTrabajoFalsa(RepositorioFalso repositorio) : IUnitOfWork
    {
        private readonly Dictionary<Guid, object> _guardadas = [];

        public Exception? ExcepcionAlGuardar { get; set; }
        public int Guardados { get; set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (ExcepcionAlGuardar is { } excepcion)
                throw excepcion;
            foreach (var credencial in repositorio.Credenciales)
            {
                var estado = (credencial.Serie, credencial.Estado, credencial.RegeneradaEnUtc, credencial.RevocadaEnUtc);
                if (_guardadas.TryGetValue(credencial.Id, out var anterior) && !anterior.Equals(estado))
                    typeof(EntidadBase).GetProperty(nameof(EntidadBase.Version))!.SetValue(credencial, Guid.NewGuid());
                _guardadas[credencial.Id] = estado;
            }

            Guardados++;
            return Task.FromResult(1);
        }
    }

    private sealed class DescarteFalso : IDescarteCambiosPendientes
    {
        public int Descartes { get; private set; }

        public void DescartarCambiosPendientes() => Descartes++;
    }

    private sealed class RepositorioFalso : ICredencialAccesoRepository
    {
        public Func<Guid, Guid, Guid, Guid?> ClienteEmpresarialVigente { get; set; } = (_, _, _) => null;

        public Task<Result<T>> ConVigenciaBloqueadaAsync<T>(
            Guid contratoId, Guid tenantOrigenId, Guid trabajadorId, bool incluirTodosLosDelTenantTec,
            Func<Guid?, IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> operacion, CancellationToken cancellationToken)
        {
            BloqueosDeTodoElTenantTec.Add(incluirTodosLosDelTenantTec);
            _diaDeLaTransaccion = DiaDeNegocio.Hoy().AddDays(DesfaseDeLaBase);
            DuranteLaEspera?.Invoke();
            return operacion(ClienteEmpresarialVigente(contratoId, tenantOrigenId, trabajadorId), OtrosContratosAsignados, cancellationToken);
        }

        public List<bool> BloqueosDeTodoElTenantTec { get; } = [];

        private DateOnly _diaDeLaTransaccion;

        /// <summary>Días que el reloj de la base va por delante (o por detrás) del de la aplicación.</summary>
        public int DesfaseDeLaBase { get; set; }

        public Task<DateOnly> DiaDeLaTransaccionAsync(CancellationToken cancellationToken) => Task.FromResult(_diaDeLaTransaccion);

        /// <summary>Lo que otra operación confirma mientras esta espera el bloqueo.</summary>
        public Action? DuranteLaEspera { get; set; }

        public IReadOnlyCollection<Guid> OtrosContratosAsignados { get; set; } = [];

        public List<CredencialAcceso> Credenciales { get; } = [];

        public Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Credenciales.FirstOrDefault(c => c.Id == id));

        public Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La emisión, la regeneración y la revocación modifican la credencial: leen con seguimiento.");

        public Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(
            Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Credenciales.FirstOrDefault(c =>
                c.TenantOrigenId == tenantOrigenId && c.TrabajadorOrigenId == trabajadorOrigenId
                && c.Estado == EstadoCredencialAcceso.Emitida));

        public Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(
            Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Credenciales
                .Where(c => c.TenantOrigenId == tenantOrigenId && c.TrabajadorOrigenId == trabajadorOrigenId)
                .Max(c => (int?)c.Serie));

        public Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(
            IReadOnlyCollection<Guid> trabajadorOrigenIds, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Los comandos leen la credencial que modifican, con seguimiento.");

        public void Agregar(CredencialAcceso credencial) => Credenciales.Add(credencial);
    }

    /// <summary>
    /// Comparte el <c>DbContext</c> con el de contratos, como en producción: cada lectura de evidencias se anota en
    /// <see cref="ContratosAccesoQueryContextFalso.AnotarLectura"/> para que cuente si queda fuera de la instantánea.
    /// </summary>
    private sealed class EvidenciasFalsas(List<EvidenciaInbound> evidencias, ContratosAccesoQueryContextFalso contratos) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound
        {
            get
            {
                contratos.AnotarLectura();
                return new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
            }
        }
    }

    private sealed class RelojMovil : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; }
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private sealed class UsuarioFalso(Guid usuario) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuario == Guid.Empty ? null : usuario);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
