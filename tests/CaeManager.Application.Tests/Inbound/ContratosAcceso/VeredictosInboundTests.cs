using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// B-22, PR 2: veredicto previo con Deshacer de 10 s y su materialización, por quien lo dio o por otro Gestor CAE con el
/// contrato en su cartera (DECISION_LOG 2026-12-12, opción A), con los dobles de
/// <see cref="EvidenciasInboundTests"/>. Lo que garantiza la base (privilegios, disparador, RLS) lo prueban en CI
/// <c>VeredictosInboundBajoRuntimeTests</c> y el test de esquema de <c>ConcedeEscrituraVeredictosInbound</c>.
/// </summary>
public partial class EvidenciasInboundTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 10, 23, 9, 0, 0, TimeSpan.Zero);
    private static readonly string HuellaDelContenido = Convert.ToHexString(SHA256.HashData(Contenido)).ToLowerInvariant();

    private readonly VeredictosFalsos _veredictos = new();
    private readonly Guid _gestor = Guid.NewGuid();

    private UsuarioFijo Gestor(Guid? id = null) => new(id ?? _gestor);

    private RegistrarVeredictoInboundCommandHandler RegistrarVeredicto(TimeProvider? reloj = null, ActorAuditoria? actor = null) =>
        new(new AutorizacionInboundQuePermite(), _contratos, _tipos, Alcance(_cliente), Gestor(), new ActorFijo(actor ?? SinImpersonacion),
            _lector, _originales, new EvidenciasQueryContextFalso(_repositorio.Agregadas), new VeredictosQueryContextFalso(_veredictos.Lista),
            _veredictos, _unidad, reloj ?? new RelojFijo(Ahora), _serializacionFechas);

    private DeshacerVeredictoInboundCommandHandler Deshacer(DateTimeOffset ahora, Guid? usuario = null) =>
        new(new AutorizacionInboundQuePermite(), _contratos, Alcance(_cliente), Gestor(usuario), _veredictos, _unidad, new RelojFijo(ahora));

    // Sin argumentos, quien materializa es el Gestor CAE que dio el veredicto, con el contrato en su cartera.
    private MaterializarVeredictosInboundCommandHandler Materializar(DateTimeOffset ahora, Guid? usuario = null, Guid? clienteVisible = null,
        ActorAuditoria? actor = null, IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>? registrar = null) =>
        new(new AutorizacionInboundQuePermite(), _contratos, Alcance(clienteVisible ?? _cliente), Gestor(usuario), new ActorFijo(actor ?? SinImpersonacion),
            new VeredictosQueryContextFalso(_veredictos.Lista), _veredictos,
            registrar ?? Registrar(clienteVisible: clienteVisible, usuario: Gestor(usuario), actor: actor, reloj: new RelojFijo(ahora)), _unidad,
            new RelojFijo(ahora), NullLogger<MaterializarVeredictosInboundCommandHandler>.Instance);

    private RegistrarVeredictoInboundCommand ComandoVeredicto(RechazoInicialEvidenciaInbound? rechazo = null) =>
        new(_contrato.Id, _documento, _tipoFormacion.Id, FechasDelOriginal, rechazo);

    private VeredictoInbound VeredictoEnVentana(DateTimeOffset registradoEn, Guid? usuario = null, string? huella = null,
        RechazoInicialEvidenciaInbound? rechazo = null)
    {
        var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, _documento, huella ?? HuellaDelContenido,
            _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
        var veredicto = rechazo is null
            ? VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, usuario ?? _gestor, registradoEn.UtcDateTime)
            : VeredictoInbound.Rechazar(objeto, ViaVeredictoInbound.Manual, rechazo.Causa, rechazo.Motivo, usuario ?? _gestor, registradoEn.UtcDateTime);
        _veredictos.Lista.Add(veredicto);
        return veredicto;
    }

    [Fact]
    public async Task Validar_registra_un_veredicto_en_ventana_con_la_huella_del_original_sin_evidencia_ni_copia()
    {
        var resultado = await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var veredicto = _veredictos.Lista.Should().ContainSingle().Subject;
        veredicto.Id.Should().Be(resultado.Valor);
        (veredicto.Estado, veredicto.Tipo, veredicto.RegistradoPorUsuarioId).Should().Be(
            (EstadoVeredictoInbound.EnVentana, TipoVeredictoInbound.Validado, _gestor));
        veredicto.HuellaOriginalSha256.Should().Be(HuellaDelContenido, "la materialización comprobará que el original no cambió");
        veredicto.RegistradoEnUtc.Should().Be(Ahora.UtcDateTime);
        _repositorio.Agregadas.Should().BeEmpty("dentro de la ventana el veredicto no tiene efectos");
        _almacen.Guardados.Should().BeEmpty("el veredicto no copia nada al Tenant del Cliente empresarial");
    }

    [Fact]
    public async Task Rechazar_registra_el_veredicto_con_su_causa_y_su_motivo()
    {
        var rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee la fecha");

        var resultado = await RegistrarVeredicto().Handle(ComandoVeredicto(rechazo), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var veredicto = _veredictos.Lista.Should().ContainSingle().Subject;
        (veredicto.Tipo, veredicto.CausaRechazo, veredicto.MotivoRechazo).Should().Be(
            (TipoVeredictoInbound.Rechazado, CausaRechazoEvidenciaInbound.Ilegible, "No se lee la fecha"));
    }

    [Fact]
    public async Task Un_segundo_veredicto_del_mismo_par_en_ventana_no_se_registra_ni_lee_el_otro_Tenant()
    {
        VeredictoEnVentana(Ahora.AddSeconds(-2));

        var resultado = await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.EnVentana);
        _veredictos.Lista.Should().ContainSingle();
        _lector.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Validar_bajo_impersonacion_o_lo_que_subio_quien_valida_no_registra_veredicto()
    {
        var impersonado = await RegistrarVeredicto(actor: ConImpersonacion).Handle(ComandoVeredicto(), CancellationToken.None);
        MarcarSubidoPorQuienLee();
        var propio = await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None);

        impersonado.Error.Should().Be(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);
        propio.Error.Should().Be(EvidenciaInboundErrores.ValidaLoQueSubio);
        _veredictos.Lista.Should().BeEmpty();
    }

    [Fact]
    public async Task El_registro_firme_no_crea_evidencia_en_un_par_con_un_veredicto_en_ventana()
    {
        VeredictoEnVentana(Ahora.AddSeconds(-2));

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.EnVentana);
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty("se comprueba antes de leer el otro Tenant");
    }

    [Fact]
    public async Task El_registro_firme_vuelve_a_comprobarlo_con_el_original_bloqueado_y_no_deja_la_copia()
    {
        // El veredicto nace entre la primera comprobación y el bloqueo del Documento original.
        _serializacionFechas.AntesDeBloquear = () => VeredictoEnVentana(Ahora.AddSeconds(-1));

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.EnVentana);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Eliminados.Should().Equal(_almacen.Guardados.Select(g => g.Referencia), "la copia sin evidencia se elimina");
    }

    [Fact]
    public async Task Un_veredicto_deshecho_o_materializado_no_bloquea_el_registro_firme()
    {
        var deshecho = VeredictoEnVentana(Ahora.AddSeconds(-2));
        deshecho.Deshacer(_gestor, Ahora.AddSeconds(-1).UtcDateTime);

        var resultado = await Registrar().Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Quien_dio_el_veredicto_lo_deshace_dentro_de_los_10_s()
    {
        var veredicto = VeredictoEnVentana(Ahora);

        var resultado = await Deshacer(Ahora.AddSeconds(10)).Handle(new DeshacerVeredictoInboundCommand(veredicto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
        _orden.Should().Contain("SaveChanges");
    }

    [Fact]
    public async Task Otro_usuario_no_lo_deshace_y_responde_no_encontrado()
    {
        var veredicto = VeredictoEnVentana(Ahora);

        var resultado = await Deshacer(Ahora.AddSeconds(1), Guid.NewGuid()).Handle(new DeshacerVeredictoInboundCommand(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public async Task Pasados_los_10_s_no_se_deshace()
    {
        var veredicto = VeredictoEnVentana(Ahora);

        var resultado = await Deshacer(Ahora.AddSeconds(10).AddTicks(10)).Handle(new DeshacerVeredictoInboundCommand(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.PlazoPasado);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Pasada_la_ventana_se_materializa_en_una_evidencia_con_la_misma_huella_y_en_el_mismo_guardado()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(1);
        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        evidencia.HuellaSha256.Should().Be(veredicto.HuellaOriginalSha256);
        (veredicto.Estado, veredicto.EvidenciaId).Should().Be((EstadoVeredictoInbound.Materializado, evidencia.Id));
        _orden.Count(o => o == "SaveChanges").Should().Be(1, "evidencia y transición van en un solo guardado");
    }

    [Fact]
    public async Task Un_rechazo_se_materializa_como_evidencia_ya_rechazada()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11),
            rechazo: new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide"));

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        (evidencia.Estado, evidencia.CausaRechazo, evidencia.MotivoRechazo).Should().Be(
            (EstadoAcreditacion.Rechazada, CausaRechazoAcreditacion.DatosErroneos, "El DNI no coincide"));
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
    }

    [Fact]
    public async Task Otro_Gestor_CAE_con_el_contrato_en_su_cartera_materializa_el_veredicto_vencido_a_nombre_de_quien_lo_dio()
    {
        // DECISION_LOG 2026-12-12, opción A: si quien dio el veredicto no vuelve a la cola, su par no queda bloqueado.
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11),
            rechazo: new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide"));
        var otroGestor = Guid.NewGuid();

        var resultado = await Materializar(Ahora, usuario: otroGestor).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(1);
        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        (evidencia.ValidadaPorUsuarioId, evidencia.RechazadaPorUsuarioId).Should().Be((_gestor, _gestor),
            "la evidencia conserva quién dio el veredicto, no quién lo materializa");
        evidencia.HuellaSha256.Should().Be(veredicto.HuellaOriginalSha256);
        (veredicto.Estado, veredicto.EvidenciaId).Should().Be((EstadoVeredictoInbound.Materializado, evidencia.Id));
    }

    [Fact]
    public async Task Un_Gestor_CAE_sin_el_contrato_en_su_cartera_no_materializa_el_veredicto_ajeno_ni_lee_el_otro_Tenant()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-30));

        var resultado = await Materializar(Ahora, usuario: Guid.NewGuid(), clienteVisible: Guid.NewGuid())
            .Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "ni se materializa ni se descarta");
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty("un contrato fuera de su cartera ni se toma en la consulta");
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task La_consulta_no_toma_los_veredictos_de_un_contrato_fuera_de_la_cartera()
    {
        // Mata quitar el filtro de cartera de la consulta: el registro lo rechazaría igual, pero ocuparía las plazas del tope.
        // El espía no comprueba la cartera: si la consulta le pasa el veredicto, lo anota.
        VeredictoEnVentana(Ahora.AddSeconds(-11));
        var espia = new RegistroEspia();

        await Materializar(Ahora, usuario: Guid.NewGuid(), clienteVisible: Guid.NewGuid(), registrar: espia)
            .Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        espia.Veredictos.Should().BeEmpty();
    }

    [Fact]
    public async Task Bajo_impersonacion_no_se_materializa_ni_el_rechazo_ajeno()
    {
        // Rechazar se admite bajo impersonación al registrar; materializar el veredicto de otro Gestor CAE, no.
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11),
            rechazo: new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee la fecha"));

        var resultado = await Materializar(Ahora, usuario: Guid.NewGuid(), actor: ConImpersonacion)
            .Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Los_que_no_pueden_aplicarse_no_ocupan_siempre_las_mismas_plazas_del_tope()
    {
        var total = MaterializarVeredictosInboundCommandHandler.MaximoPorLlamada + 5;
        for (var i = 0; i < total; i++)
        {
            var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, Guid.NewGuid(), HuellaDelContenido,
                _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
            _veredictos.Lista.Add(VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, Ahora.AddSeconds(-60 - i).UtcDateTime));
        }
        var ordenados = _veredictos.Lista.OrderBy(v => v.RegistradoEnUtc).ThenBy(v => v.Id).Select(v => v.Id).ToList();
        // La primera lectura empieza en el último candidato (segundos del reloj % total == total - 1) y da la vuelta al principio.
        var desfase = (total - 1 - (int)(Ahora.UtcTicks / TimeSpan.TicksPerSecond % total) + total) % total;
        var ahora = Ahora.AddSeconds(desfase);
        var espia = new RegistroEspia();

        await Materializar(ahora, registrar: espia).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        var primera = espia.Veredictos.ToList();
        await Materializar(ahora.AddSeconds(1), registrar: espia).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        var segunda = espia.Veredictos.Skip(primera.Count).ToList();

        primera.Should().Equal(ordenados.TakeLast(1).Concat(ordenados.Take(MaterializarVeredictosInboundCommandHandler.MaximoPorLlamada - 1)),
            "empieza en el último y sigue por el principio");
        segunda.Should().Equal(ordenados.Take(MaterializarVeredictosInboundCommandHandler.MaximoPorLlamada),
            "la lectura siguiente empieza en otro punto");
        primera.Concat(segunda).Distinct().Should().HaveCount(MaterializarVeredictosInboundCommandHandler.MaximoPorLlamada + 1,
            "entre las dos prueban alguno que la otra no tomó");
        _veredictos.Lista.Should().OnlyContain(v => v.Estado == EstadoVeredictoInbound.EnVentana, "«no encontrado» no descarta");
    }

    [Fact]
    public async Task Dentro_de_la_ventana_no_lo_materializa_ni_otro_Gestor_CAE_ni_quien_lo_dio()
    {
        var reciente = VeredictoEnVentana(Ahora.AddSeconds(-5));

        var otro = await Materializar(Ahora, usuario: Guid.NewGuid()).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        var propio = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        var directo = await Registrar(usuario: Gestor(Guid.NewGuid())).Handle(Comando() with { VeredictoId = reciente.Id }, CancellationToken.None);

        (otro.Valor, propio.Valor).Should().Be((0, 0));
        directo.Error.Should().Be(VeredictoInboundErrores.EnPlazo);
        reciente.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "dentro de la ventana solo cabe el Deshacer de quien lo dio");
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_otro_Gestor_CAE_subio_la_version_no_materializa_ni_descarta_el_veredicto_ajeno()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        MarcarSubidoPorQuienLee();

        var resultado = await Materializar(Ahora, usuario: Guid.NewGuid()).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "queda para quien lo dio o para otro Gestor CAE con cartera");
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_archivo_cambio_desde_el_veredicto_se_descarta_sin_evidencia_ni_copia()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11), huella: new string('a', 64));

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado, "libera el par para decidir de nuevo");
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty("la huella se compara antes de copiar nada al Tenant del Cliente empresarial");
    }

    [Fact]
    public async Task Sin_cartera_hoy_el_veredicto_no_se_descarta_y_sigue_en_ventana()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        _lector.Autorizacion = _lector.Autorizacion! with { VigenteHoy = false };

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "«no encontrado» puede ser pasajero y descartar es irrevocable");
        _orden.Should().NotContain("SaveChanges");
    }

    [Fact]
    public async Task Con_otro_tipo_o_con_otras_fechas_el_veredicto_no_se_materializa()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));

        var otroTipo = await Registrar(usuario: Gestor()).Handle(
            Comando(_tipoEmpresa) with { VeredictoId = veredicto.Id }, CancellationToken.None);
        var otrasFechas = await Registrar(usuario: Gestor()).Handle(
            Comando() with { VeredictoId = veredicto.Id, FechasVistas = FechasDelOriginal with { Vencimiento = null } }, CancellationToken.None);

        otroTipo.Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        otrasFechas.Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public async Task El_registro_con_veredicto_exige_que_este_vencido_y_diga_lo_mismo()
    {
        var enPlazo = VeredictoEnVentana(Ahora.AddSeconds(-5));
        var comando = Comando() with { VeredictoId = enPlazo.Id };

        var dentro = await Registrar(usuario: Gestor()).Handle(comando, CancellationToken.None);
        var otroTipo = await Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora.AddSeconds(6)))
            .Handle(comando with { Rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Otro, "x") }, CancellationToken.None);

        dentro.Error.Should().Be(VeredictoInboundErrores.EnPlazo);
        otroTipo.Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        _repositorio.Agregadas.Should().BeEmpty();
        enPlazo.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    // Registra qué veredictos intenta materializar y responde «no encontrado», un error que no descarta.
    private sealed class RegistroEspia : IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>
    {
        public List<Guid> Veredictos { get; } = [];

        public Task<Result<Guid>> Handle(RegistrarEvidenciaInboundCommand request, CancellationToken cancellationToken)
        {
            Veredictos.Add(request.VeredictoId!.Value);
            return Task.FromResult(Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada));
        }
    }

    private sealed class VeredictosFalsos : IVeredictoInboundRepository
    {
        public List<VeredictoInbound> Lista { get; } = [];

        public Task<VeredictoInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Lista.FirstOrDefault(v => v.Id == id));

        public Task<VeredictoInbound?> ObtenerBloqueadoAsync(Guid id, CancellationToken cancellationToken) =>
            ObtenerPorIdAsync(id, cancellationToken);

        public Task AgregarAsync(VeredictoInbound veredicto, CancellationToken cancellationToken)
        {
            Lista.Add(veredicto);
            return Task.CompletedTask;
        }
    }

    private sealed class VeredictosQueryContextFalso(List<VeredictoInbound> veredictos) : IVeredictosInboundQueryContext
    {
        public IQueryable<VeredictoInbound> VeredictosInbound => new TestAsyncQueryable<VeredictoInbound>(veredictos.AsQueryable());
    }

    private sealed class UsuarioFijo(Guid id) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
