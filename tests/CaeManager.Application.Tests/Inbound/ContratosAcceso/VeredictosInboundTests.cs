using System.Data.Common;
using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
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
    [Fact]
    public async Task La_confirmacion_generica_no_sustituye_la_confirmacion_de_identidad()
    {
        var revision = new RevisionValidacionInbound(FallosValidacionInbound.Identidad, false);
        (await RegistrarVeredicto().Handle(ComandoVeredicto() with { Revision = revision }, default))
            .Error.Should().Be(VeredictoInboundErrores.RevisionInvalida);
        (await Registrar().Handle(Comando() with { Revision = revision }, default))
            .Error.Should().Be(VeredictoInboundErrores.RevisionInvalida);
        _veredictos.Lista.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reabrir_conserva_solo_los_fallos_y_la_confirmacion_del_autor(bool acepta)
    {
        var fallos = FallosValidacionInbound.Identidad | FallosValidacionInbound.FirmaOSello;
        var revision = new RevisionValidacionInbound(fallos, acepta);
        var comando = ComandoVeredicto(acepta ? null : new(CausaRechazoEvidenciaInbound.DatosErroneos, "Revisa la identidad."))
            with
        { Revision = revision };
        (await RegistrarVeredicto().Handle(comando, default)).EsExitoso.Should().BeTrue();
        var veredicto = _veredictos.Lista.Single();
        veredicto.CriteriosIncumplidos.Should().Be(fallos);
        veredicto.IdentidadConfirmada.Should().Be(acepta);
        (await Materializar(Ahora.AddSeconds(11), usuario: Guid.NewGuid()).Handle(new(veredicto.Id), default)).Valor.Should().Be(1);
        var contexto = new EvidenciasQueryContextFalso(_repositorio.Agregadas);
        var consulta = new ObtenerEvidenciaInboundPorIdQueryHandler(contexto, _tipos, _contratos, Alcance(_cliente),
            new UsuarioConRol("GestorCae"), new AutorizacionInboundQuePermite());
        var detalle = await consulta.Handle(new(_repositorio.Agregadas.Single().Id), default);
        detalle!.Revision.Should().Be(revision);
        detalle.ValidadaPorUsuarioId.Should().Be(_gestor);
    }

    private static readonly DateTimeOffset Ahora = new(2026, 10, 23, 9, 0, 0, TimeSpan.Zero);
    private static readonly string HuellaDelContenido = Convert.ToHexString(SHA256.HashData(Contenido)).ToLowerInvariant();

    private readonly VeredictosFalsos _veredictos = new();
    private readonly Guid _gestor = Guid.NewGuid();

    private UsuarioFijo Gestor(Guid? id = null) => new(id ?? _gestor, huellaSello: _huellaSello);
    private string? _huellaSello;

    private RegistrarVeredictoInboundCommandHandler RegistrarVeredicto(TimeProvider? reloj = null, ActorAuditoria? actor = null,
        IEvidenciasInboundQueryContext? evidencias = null) =>
        new(new AutorizacionInboundQuePermite(), _contratos, PlantillasLeidas(), _tipos, Alcance(_cliente), Gestor(), new ActorFijo(actor ?? SinImpersonacion),
            _lector, _originales, evidencias ?? new EvidenciasQueryContextFalso(_repositorio.Agregadas), new VeredictosQueryContextFalso(_veredictos.Lista),
            _veredictos, _unidad, reloj ?? new RelojFijo(Ahora), _serializacionFechas);

    private readonly DescarteContado _descarte = new();

    private DeshacerVeredictoInboundCommandHandler Deshacer(DateTimeOffset ahora, Guid? usuario = null) =>
        new(new AutorizacionInboundQuePermite(), _contratos, Alcance(_cliente), Gestor(usuario), _veredictos, _unidad, new RelojFijo(ahora),
            _descarte);

    // Sin argumentos, quien materializa es el Gestor CAE que dio el veredicto, con el contrato en su cartera.
    private MaterializarVeredictosInboundCommandHandler Materializar(DateTimeOffset ahora, Guid? usuario = null, Guid? clienteVisible = null,
        ActorAuditoria? actor = null, IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>? registrar = null) =>
        new(new AutorizacionInboundQuePermite(), _contratos, Alcance(clienteVisible ?? _cliente), Gestor(usuario), new ActorFijo(actor ?? SinImpersonacion),
            new VeredictosQueryContextFalso(_veredictos.Lista), _veredictos,
            registrar ?? Registrar(clienteVisible: clienteVisible, usuario: Gestor(usuario), actor: actor, reloj: new RelojFijo(ahora)), _unidad,
            _descarte, new RelojFijo(ahora), NullLogger<MaterializarVeredictosInboundCommandHandler>.Instance);

    private RegistrarVeredictoInboundCommand ComandoVeredicto(RechazoInicialEvidenciaInbound? rechazo = null) =>
        new(_contrato.Id, _documento, _tipoFormacion.Id, FechasDelOriginal, HuellaDelContenido, rechazo)
        { Visualizacion = new(_gestor, _documento, HuellaDelContenido), IdentidadVista = new("12345678Z") };

    [Theory]
    [InlineData("individual")]
    [InlineData("firme")]
    [InlineData("lote")]
    public async Task Si_cambia_el_numero_entre_el_listado_y_el_bloqueo_no_se_guarda_la_decision(string via)
    {
        var comando = via == "lote" ? await ProponerAsync(OtroCentro().Id) : ComandoVeredicto();
        var firme = Comando();
        _serializacionFechas.AntesDeBloquear = () =>
            _lector.Documentos[0] = _lector.Documentos[0] with { TrabajadorDni = "X1234567L" };

        var resultado = via switch
        {
            "lote" => await RegistroLote().Handle(comando, default),
            "firme" => await Registrar().Handle(firme, default),
            _ => await RegistrarVeredicto().Handle(comando, default)
        };

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _veredictos.Lista.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public void El_numero_visto_no_aparece_en_el_texto_ni_en_el_json_de_los_comandos()
    {
        var vista = new NumeroIdentidadVisto("12345678Z");
        foreach (var comando in new object[]
        {
            Comando(), ComandoVeredicto(),
            new ValidarEvidenciaInboundCommand(Guid.NewGuid(), FechasDelOriginal, Guid.NewGuid()) { IdentidadVista = vista },
            new DecidirRevalidacionInboundCommand(_contrato.Id, _documento, null, AccionRevalidacionInbound.Validar)
                { IdentidadVista = vista }
        })
        {
            comando.ToString().Should().NotContain("12345678Z");
            System.Text.Json.JsonSerializer.Serialize(comando).Should().NotContain("12345678Z");
        }
    }

    [Fact]
    public async Task La_huella_sin_visualizacion_del_mismo_autor_documento_y_version_no_acredita_la_lectura()
    {
        foreach (var vista in new VisualizacionInbound?[]
        {
            null, new(Guid.NewGuid(), _documento, HuellaDelContenido),
            new(_gestor, Guid.NewGuid(), HuellaDelContenido), new(_gestor, _documento, new string('0', 64))
        })
        {
            (await RegistrarVeredicto().Handle(ComandoVeredicto() with { Visualizacion = vista }, default))
                .Error.Should().Be(VeredictoInboundErrores.ArchivoNoExaminado);
            (await Registrar().Handle(Comando() with { Visualizacion = vista }, default))
                .Error.Should().Be(VeredictoInboundErrores.ArchivoNoExaminado);
        }
        _veredictos.Lista.Should().BeEmpty();
    }

    private VeredictoInbound VeredictoEnVentana(DateTimeOffset registradoEn, Guid? usuario = null, string? huella = null,
        RechazoInicialEvidenciaInbound? rechazo = null)
    {
        var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, _documento, huella ?? HuellaDelContenido,
            _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
        var veredicto = rechazo is null
            ? VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, usuario ?? _gestor, registradoEn.UtcDateTime, selloAutorSha256: _huellaSello)
            : VeredictoInbound.Rechazar(objeto, ViaVeredictoInbound.Manual, rechazo.Causa, rechazo.Motivo, usuario ?? _gestor, registradoEn.UtcDateTime, selloAutorSha256: _huellaSello);
        _veredictos.Lista.Add(veredicto);
        return veredicto;
    }

    [Fact]
    public async Task El_validador_admite_Incompleto_solo_sin_lote()
    {
        var lote = await ProponerAsync(OtroCentro().Id);
        var incompleto = ComandoVeredicto(new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo."));
        var validador = new RegistrarVeredictoInboundCommandValidator();

        validador.Validate(lote).IsValid.Should().BeTrue();
        validador.Validate(incompleto).IsValid.Should().BeTrue();
        validador.Validate(incompleto with { Lote = lote.Lote }).Errors.Should().ContainSingle()
            .Which.PropertyName.Should().Be("Rechazo.Causa");
    }

    [Fact]
    public async Task Incompleto_exige_motivo_incluso_sin_pipeline()
    {
        var comando = ComandoVeredicto(new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "  "));
        var validacion = new RegistrarVeredictoInboundCommandValidator().Validate(comando);
        validacion.Errors.Should().ContainSingle().Which.PropertyName.Should().Be("Rechazo.Motivo");

        Func<Task> ejecutar = () => RegistrarVeredicto().Handle(comando, CancellationToken.None);
        var fallo = await ejecutar.Should().ThrowAsync<ValidationException>();
        fallo.Which.Errors.Should().BeEquivalentTo(validacion.Errors);
        _veredictos.Lista.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_lote_conserva_su_comprobante_y_comunica_el_vencimiento_comun()
    {
        var comando = await ProponerAsync(OtroCentro().Id);
        var alta = (await RegistroLote().Handle(comando, CancellationToken.None)).Should().BeOfType<ResultadoLoteInbound>().Subject;

        alta.ComprobanteDeshacer.Should().NotBeNullOrEmpty();
        _veredictos.Lista.Should().HaveCount(2).And.OnlyContain(v => v.EfectivoDesdeUtc == alta.EfectivoDesdeUtc.UtcDateTime);
        alta.Valor.Should().Be(_veredictos.Lista[0].Id);
        _veredictos.LecturasPorId.Should().Be(0, "una relectura fallida después del alta perdería el comprobante");
    }

    [Fact]
    public async Task El_registro_devuelve_el_vencimiento_del_veredicto_guardado()
    {
        var alta = await RegistrarVeredicto().Handle(ComandoVeredicto(), CancellationToken.None);
        var guardado = _veredictos.Lista.Should().ContainSingle().Subject;
        alta.Should().BeOfType<ResultadoVeredictoInbound>().Subject.EfectivoDesdeUtc.UtcDateTime
            .Should().Be(guardado.EfectivoDesdeUtc);
    }

    [Fact]
    public async Task Incompleto_se_puede_deshacer_a_los_diez_segundos_sin_copia_ni_evidencia()
    {
        var rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta una página. La segunda.");
        var alta = await RegistrarVeredicto().Handle(ComandoVeredicto(rechazo), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        var veredicto = _veredictos.Lista.Should().ContainSingle().Subject;
        (veredicto.CausaRechazo, veredicto.MotivoRechazo).Should().Be((rechazo.Causa, rechazo.Motivo));

        var resultado = await Deshacer(Ahora.AddSeconds(10)).Handle(new DeshacerVeredictoInboundCommand(alta.Valor), CancellationToken.None);
        await Materializar(Ahora.AddSeconds(11)).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
        _almacen.Guardados.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_decision_guarda_la_huella_del_sello_de_la_sesion_que_la_toma(bool rechaza)
    {
        _huellaSello = HuellaSelloSeguridad.De("sello-de-la-sesion");
        var rechazo = rechaza ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee") : null;

        (await RegistrarVeredicto().Handle(ComandoVeredicto(rechazo), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _veredictos.Lista.Should().ContainSingle().Which.SelloAutorSha256.Should().Be(_huellaSello);
    }

    [Fact]
    public async Task Las_decisiones_del_lote_guardan_la_huella_del_sello_de_la_sesion()
    {
        var lote = await ProponerAsync(OtroCentro().Id);
        _huellaSello = HuellaSelloSeguridad.De("sello-de-la-sesion");

        (await RegistroLote().Handle(lote, CancellationToken.None)).EsExitoso.Should().BeTrue();

        _veredictos.Lista.Should().NotBeEmpty().And.OnlyContain(v => v.SelloAutorSha256 == _huellaSello);
    }

    [Fact]
    public async Task Un_id_de_veredicto_no_permite_inventar_que_falta()
    {
        var rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo. El segundo.");
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11), rechazo: rechazo);
        var comando = Comando() with { VeredictoId = veredicto.Id, Rechazo = rechazo with { Motivo = "Otro motivo." } };

        var resultado = await Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora)).Handle(comando, CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        _almacen.Guardados.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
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

    /// <summary>Solo cambia el archivo: ni el Documento, ni sus fechas, ni su referencia.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(CausaRechazoEvidenciaInbound.Ilegible)]
    [InlineData(CausaRechazoEvidenciaInbound.Incompleto)]
    public async Task El_veredicto_vale_para_el_archivo_entregado_a_quien_decide(CausaRechazoEvidenciaInbound? causa)
    {
        var comando = ComandoVeredicto(causa is { } motivo ? new RechazoInicialEvidenciaInbound(motivo, "Revisa la segunda página.") : null);
        var siguiente = "%PDF segunda entrega"u8.ToArray();
        _originales.Archivos[(_tenantContratista, _referenciaOriginal)] = siguiente;

        (await RegistrarVeredicto().Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.ArchivoNoExaminado);
        _veredictos.Lista.Should().BeEmpty();

        var huella = Convert.ToHexString(SHA256.HashData(siguiente)).ToLowerInvariant();
        (await RegistrarVeredicto().Handle(comando with { HuellaVista = huella, Visualizacion = new(_gestor, _documento, huella) }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        _veredictos.Lista.Should().ContainSingle().Which.HuellaOriginalSha256.Should().Be(huella);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CausaRechazoEvidenciaInbound.Ilegible)]
    [InlineData(CausaRechazoEvidenciaInbound.Incompleto)]
    public async Task Sin_el_archivo_entregado_no_hay_veredicto(CausaRechazoEvidenciaInbound? causa)
    {
        var comando = ComandoVeredicto(causa is { } motivo ? new RechazoInicialEvidenciaInbound(motivo, "Revisa la segunda página.") : null);

        (await RegistrarVeredicto().Handle(comando with { HuellaVista = null }, CancellationToken.None))
            .Error.Should().Be(VeredictoInboundErrores.ArchivoNoExaminado);

        _veredictos.Lista.Should().BeEmpty();
        _originales.Aperturas.Should().BeEmpty("no se abre el original para acabar negando la decisión");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_registro_firme_de_un_documento_ordinario_tambien_compara_la_huella_que_recibe(bool rechazo)
    {
        var comando = rechazo ? ComandoRechazo() : Comando();

        var resultado = await Registrar().Handle(comando with { HuellaVista = new string('0', 64) }, CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.ArchivoNoExaminado);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_registro_firme_de_un_documento_ordinario_exige_la_huella_del_archivo_entregado(bool rechazo)
    {
        var comando = rechazo ? ComandoRechazo() : Comando();

        var resultado = await Registrar().Handle(comando with { HuellaVista = null }, CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.ArchivoNoExaminado);
        _originales.Aperturas.Should().BeEmpty("no se abre el original para acabar negando el registro");
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_materializacion_no_trae_huella_propia_y_vale_la_de_su_veredicto(bool cambiado)
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        if (cambiado)
            _originales.Archivos[(_tenantContratista, _referenciaOriginal)] = "%PDF-1.7 segunda entrega"u8.ToArray();

        var resultado = await Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora))
            .Handle(Comando() with { VeredictoId = veredicto.Id, HuellaVista = null }, CancellationToken.None);

        resultado.EsExitoso.Should().Be(!cambiado);
        if (cambiado)
            resultado.Error.Should().Be(VeredictoInboundErrores.OriginalCambiado);
        _repositorio.Agregadas.Should().HaveCount(cambiado ? 0 : 1);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validar_admite_hoy_en_Madrid_pero_no_manana_ni_con_veredicto_ni_en_firme(bool enFirme)
    {
        // En Madrid ya es día 24, aunque en UTC todavía sea 23.
        var reloj = new RelojFijo(new DateTimeOffset(2026, 10, 23, 23, 0, 0, TimeSpan.Zero));
        Task<Result<Guid>> Validar(DateOnly emision)
        {
            _lector.Documentos[0] = _lector.Documentos[0] with { FechaEmision = emision };
            var fechas = FechasDelOriginal with { Emision = emision };
            return enFirme
                ? Registrar(reloj: reloj).Handle(Comando() with { FechasVistas = fechas }, CancellationToken.None)
                : RegistrarVeredicto(reloj).Handle(ComandoVeredicto() with { FechasVistas = fechas }, CancellationToken.None);
        }

        (await Validar(new DateOnly(2026, 10, 25))).Error.Should().Be(EvidenciaInboundErrores.EmisionFutura);
        _veredictos.Lista.Should().BeEmpty();
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty();
        (await Validar(new DateOnly(2026, 10, 24))).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(CausaRechazoEvidenciaInbound.DatosErroneos, "Revisa la fecha.")]
    [InlineData(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo. Revisa la fecha.")]
    public async Task Una_emision_futura_se_conserva_al_rechazar_o_marcar_incompleto_y_materializar(
        CausaRechazoEvidenciaInbound causa, string motivo)
    {
        var emision = DiaDeNegocio.De(Ahora).AddDays(1);
        var fechas = new FechasDocumentoVistas(emision, emision.AddYears(1));
        _lector.Documentos[0] = _lector.Documentos[0] with { FechaEmision = emision, FechaVencimiento = fechas.Vencimiento };
        var comando = ComandoVeredicto(new RechazoInicialEvidenciaInbound(causa, motivo)) with { FechasVistas = fechas };

        var resultado = await RegistrarVeredicto().Handle(comando, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var veredicto = _veredictos.Lista.Should().ContainSingle().Subject;
        veredicto.FechaEmisionVista.Should().Be(emision);
        await Materializar(Ahora.AddSeconds(11)).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        (evidencia.Estado, evidencia.CausaRechazo, evidencia.MotivoRechazo).Should().Be(
            (EstadoEvidenciaInbound.Rechazada, causa, motivo));
        (evidencia.FechaEmision, evidencia.FechaVencimiento).Should().Be((emision, fechas.Vencimiento));
    }

    [Fact]
    public async Task El_rechazo_firme_admite_una_emision_futura()
    {
        var emision = DiaDeNegocio.De(Ahora).AddDays(1);
        _lector.Documentos[0] = _lector.Documentos[0] with { FechaEmision = emision };
        var comando = ComandoRechazo() with { FechasVistas = FechasDelOriginal with { Emision = emision } };

        (await Registrar().Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
        _repositorio.Agregadas.Should().ContainSingle().Which.Estado.Should().Be(EstadoEvidenciaInbound.Rechazada);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_peticion_que_esperaba_el_bloqueo_no_vuelve_a_decidir_lo_que_otra_decidio_y_deshizo(bool rechazar)
    {
        var rechazo = rechazar ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.") : null;
        _serializacionFechas.AntesDeBloquear = () =>
            VeredictoEnVentana(Ahora.AddSeconds(-2)).Deshacer(_gestor, Ahora.AddSeconds(-1).UtcDateTime);

        var resultado = await RegistrarVeredicto().Handle(ComandoVeredicto(rechazo), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.OtraDecisionMientras);
        _veredictos.Lista.Should().ContainSingle().Which.Estado.Should().Be(EstadoVeredictoInbound.Deshecho);

        // Quien vuelve a decidir después, con lo deshecho ya a la vista, sí registra la suya.
        _serializacionFechas.AntesDeBloquear = null;
        (await RegistrarVeredicto().Handle(ComandoVeredicto(rechazo), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _veredictos.Lista.Should().HaveCount(2);
    }

    [Fact]
    public async Task Si_la_otra_decision_se_deshace_mientras_se_comprueba_si_esta_en_ventana_tampoco_se_vuelve_a_decidir()
    {
        var otra = VeredictoEnVentana(Ahora.AddSeconds(-2));
        // Se deshace después de leer los ya resueltos y antes de mirar si hay uno en ventana.
        var evidencias = new EvidenciasEnInstantanea(_repositorio.Agregadas, () =>
        {
            if (otra.Estado == EstadoVeredictoInbound.EnVentana)
                otra.Deshacer(_gestor, Ahora.AddSeconds(-1).UtcDateTime);
        });

        var resultado = await RegistrarVeredicto(evidencias: evidencias).Handle(ComandoVeredicto(), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.OtraDecisionMientras);
        _veredictos.Lista.Should().ContainSingle().Which.Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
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

    // La evidencia lleva la hora en que se materializa: sin esta comprobación, lo validado cuando se pedía uno general contaría como
    // aceptado después de pedir el específico (CA-16).
    [Fact]
    public async Task Lo_validado_antes_de_pedir_un_documento_especifico_no_se_materializa_y_vuelve_a_la_cola()
    {
        Incluye(AmbitoDocumentoRequisito.EspecificoCentro, alta: Ahora.AddSeconds(-5));
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        _repositorio.Agregadas.Should().BeEmpty();
        _almacen.Guardados.Should().BeEmpty("se comprueba antes de copiar el archivo");
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado, "el par queda libre para decidirlo con lo que se pide ahora");
    }

    [Theory]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, -12, false, "ya se pedía al validar")]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, -5, false, "lo general no tiene corte")]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, -5, true, "un rechazo no acredita nada")]
    public async Task Lo_demas_se_materializa_igual(AmbitoDocumentoRequisito ambito, int segundosDelAlta, bool rechazado, string porque)
    {
        Incluye(ambito, alta: Ahora.AddSeconds(segundosDelAlta));
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11), rechazo: rechazado
            ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide") : null);

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado, porque);
        _repositorio.Agregadas.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_el_documento_especifico_se_pide_mientras_se_materializa_tampoco_se_registra()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        // Después de la primera comprobación y de copiar el archivo, antes de guardar.
        _veredictos.AlBloquear = _ =>
        {
            if (_ajustes.Count == 0)
                Incluye(AmbitoDocumentoRequisito.EspecificoCentro, alta: Ahora);
        };

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        _ajustes.Should().ContainSingle("control: se llegó a bloquear el veredicto");
        _repositorio.Agregadas.Should().BeEmpty();
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    /// <summary>
    /// Lo mismo si lo empieza a pedir una plantilla: por un requisito nuevo, por una Actividad o un riesgo que llegan al contrato o por
    /// el tipo equivalente. Lo que ya se pedía al validar, lo general y un rechazo se registran.
    /// </summary>
    [Theory]
    [InlineData("requisito nuevo", false)]
    [InlineData("requisito anterior", true)]
    [InlineData("requisito general", true)]
    [InlineData("de otro tipo", true)]
    [InlineData("equivalente", false)]
    [InlineData("equivalente retirada", true)]
    [InlineData("Actividad nueva", false)]
    [InlineData("Actividad que empieza mañana", false)]
    [InlineData("Actividad anterior", true)]
    [InlineData("riesgo nuevo", false)]
    [InlineData("riesgo sin validar", true)]
    [InlineData("rechazo", true)]
    public async Task Una_plantilla_que_pide_un_documento_especifico_despues_de_validar_devuelve_el_documento_a_la_cola(
        string caso, bool seRegistra)
    {
        var antes = Ahora.AddDays(-30).UtcDateTime;
        var enVentana = Ahora.AddSeconds(-5).UtcDateTime;
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var riesgo = RiesgoCatalogo.Nuevo("caida-en-altura", "Caída de personas a distinto nivel");
        var porActividad = caso.StartsWith("Actividad", StringComparison.Ordinal);
        var porRiesgo = caso.StartsWith("riesgo", StringComparison.Ordinal);
        var plantilla = porActividad ? PlantillaRequisitos.ParaActividad(actividad)
            : porRiesgo ? PlantillaRequisitos.ParaRiesgo(riesgo) : PlantillaRequisitos.ParaExigenciasDe(_cliente);
        var tipo = _tipoFormacion;
        if (caso.StartsWith("equivalente", StringComparison.Ordinal) || caso == "de otro tipo")
        {
            tipo = new TipoDocumento("Formación del Centro", null, false, 7, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            _tipos.ListaTiposDocumento.Add(tipo);
        }
        var requisito = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
            porActividad || porRiesgo ? OrigenRequisito.PropioTenant : OrigenRequisito.ExigenciaN3,
            ModoVigenciaRequisito.SinVencimiento, null, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            caso == "requisito general" ? AmbitoDocumentoRequisito.GeneralTec : AmbitoDocumentoRequisito.EspecificoTce));
        FijarAlta(requisito, porActividad || porRiesgo || caso == "requisito anterior" ? antes : enVentana);
        _plantillas.Plantillas.Add(plantilla);
        if (caso.StartsWith("equivalente", StringComparison.Ordinal))
        {
            var equivalencia = EquivalenciaDocumental.Crear(_tipoFormacion, requisito);
            if (caso == "equivalente retirada")
                equivalencia.Retirar();
            _equivalencias.Add(equivalencia);
        }
        if (porActividad)
        {
            var hoy = DiaDeNegocio.De(Ahora.UtcDateTime);
            var anadida = ActividadContrato.Anadir(_contrato, actividad, _gestor,
                caso == "Actividad que empieza mañana" ? hoy.AddDays(1) : hoy, hoy);
            FijarAlta(anadida, caso == "Actividad anterior" ? antes : enVentana);
            _contratos.ListaActividades.Add(anadida);
        }
        if (porRiesgo)
        {
            var propuesto = RiesgoContrato.Proponer(_contrato.Id, riesgo, _gestor);
            if (caso == "riesgo nuevo")
                propuesto.Validar(_gestor, enVentana);
            _contratos.ListaRiesgos.Add(propuesto);
        }
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11), rechazo: caso == "rechazo"
            ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide") : null);

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        veredicto.Estado.Should().Be(seRegistra ? EstadoVeredictoInbound.Materializado : EstadoVeredictoInbound.Descartado);
        _repositorio.Agregadas.Should().HaveCount(seRegistra ? 1 : 0);
    }

    private static void FijarAlta(object entidad, DateTime alta) =>
        entidad.GetType().GetProperty(nameof(RequisitoPlantilla.CreadoEnUtc))!.SetValue(entidad, alta);

    private void Incluye(AmbitoDocumentoRequisito ambito, DateTimeOffset alta)
    {
        var dia = DiaDeNegocio.De(alta.UtcDateTime);
        var ajuste = AjusteRequisitoContrato.Incluir(_contrato.Id, _tipoFormacion,
            new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true, TiposContratacion.Todos, false, null, ambito),
            "Lo pide la dirección de la obra", _gestor, dia, null, dia);
        typeof(AjusteRequisitoContrato).GetProperty(nameof(AjusteRequisitoContrato.CreadoEnUtc))!.SetValue(ajuste, alta.UtcDateTime);
        _ajustes.Add(ajuste);
    }

    [Theory]
    [InlineData(CausaRechazoEvidenciaInbound.DatosErroneos, "El DNI no coincide")]
    [InlineData(CausaRechazoEvidenciaInbound.Incompleto, "Falta una página. La segunda.")]
    public async Task Un_rechazo_se_materializa_como_evidencia_ya_rechazada(CausaRechazoEvidenciaInbound causa, string motivo)
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11),
            rechazo: new RechazoInicialEvidenciaInbound(causa, motivo));

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        var evidencia = _repositorio.Agregadas.Should().ContainSingle().Subject;
        (evidencia.Estado, evidencia.CausaRechazo, evidencia.MotivoRechazo).Should().Be(
            (EstadoEvidenciaInbound.Rechazada, causa, motivo));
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

    [Theory]
    [InlineData(30)]
    [InlineData(1)]
    public async Task Con_30_candidatos_estables_y_lecturas_periodicas_se_prueban_todos_en_dos_lecturas(int segundosEntreLecturas)
    {
        // Mata un desplazamiento sacado del reloj: con 30 candidatos y una lectura cada 30 s, el segundo del reloj % 30 es
        // siempre el mismo y los cinco que no caben en el tope no se intentarían nunca.
        const int total = 30;
        for (var i = 0; i < total; i++)
        {
            var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, Guid.NewGuid(), HuellaDelContenido,
                _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
            _veredictos.Lista.Add(VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, Ahora.AddSeconds(-60 - i).UtcDateTime));
        }
        var espia = new RegistroEspia();
        var lecturas = new List<List<Guid>>();

        for (var lectura = 0; lectura < 2; lectura++)
        {
            var antes = espia.Veredictos.Count;
            await Materializar(Ahora.AddSeconds(lectura * segundosEntreLecturas), registrar: espia)
                .Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
            lecturas.Add(espia.Veredictos.Skip(antes).ToList());
        }

        lecturas.Should().OnlyContain(l => l.Count == MaterializarVeredictosInboundCommandHandler.MaximoPorLlamada, "cada lectura respeta el tope");
        lecturas.SelectMany(l => l).Distinct().Should().HaveCount(total, "ceil(30 / 25) = 2 lecturas seguidas prueban todos los candidatos");
        _veredictos.Lista.Should().OnlyContain(v => v.Estado == EstadoVeredictoInbound.EnVentana, "«no encontrado» no descarta");
    }

    private Task<EstadoVeredictoInbound?> Estado(Guid veredictoId, Guid? usuario = null, Guid? clienteVisible = null) =>
        new ObtenerEstadoVeredictoInboundQueryHandler(new AutorizacionInboundQuePermite(), _contratos, Alcance(clienteVisible ?? _cliente),
            Gestor(usuario), new VeredictosQueryContextFalso(_veredictos.Lista))
            .Handle(new ObtenerEstadoVeredictoInboundQuery(veredictoId), CancellationToken.None);

    [Fact]
    public async Task Con_26_vencidos_el_pedido_se_aplica_aunque_sea_el_ultimo_y_respeta_el_tope()
    {
        for (var i = 0; i < MaterializarVeredictosInboundCommandHandler.MaximoPorLlamada; i++)
        {
            var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, Guid.NewGuid(), HuellaDelContenido,
                _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
            _veredictos.Lista.Add(VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, Ahora.AddSeconds(-60 - i).UtcDateTime));
        }
        var pedido = VeredictoEnVentana(Ahora.AddSeconds(-11));
        var espia = new RegistroEspia();

        // Sin la prioridad, el más reciente de 26 queda fuera de la primera lectura.
        await Materializar(Ahora, registrar: espia).Handle(new MaterializarVeredictosInboundCommand(pedido.Id), CancellationToken.None);
        espia.Veredictos.Should().HaveCount(MaterializarVeredictosInboundCommandHandler.MaximoPorLlamada).And.OnlyHaveUniqueItems()
            .And.StartWith(pedido.Id);
        (await Estado(pedido.Id)).Should().Be(EstadoVeredictoInbound.EnVentana, "intentarlo no es aplicarlo");

        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(pedido.Id), CancellationToken.None);
        (await Estado(pedido.Id)).Should().Be(EstadoVeredictoInbound.Materializado);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task El_servidor_no_aplica_sin_sello_coincidente_y_permite_la_resolucion_manual(bool alDecidir, bool alAplicar)
    {
        _huellaSello = alDecidir ? HuellaSelloSeguridad.De("sesion-anterior") : null;
        var pedido = VeredictoEnVentana(Ahora.AddSeconds(-11));
        _huellaSello = alAplicar ? HuellaSelloSeguridad.De("sesion-nueva") : null;
        var comando = new MaterializarVeredictosInboundCommand(pedido.Id) { SoloElPedido = true };
        (await Materializar(Ahora).Handle(comando, default)).Valor.Should().Be(0);
        pedido.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _repositorio.Agregadas.Should().BeEmpty();
        _originales.Aperturas.Should().BeEmpty();
        (await Materializar(Ahora, usuario: Guid.NewGuid()).Handle(new(pedido.Id), default)).Valor.Should().Be(1);
        _repositorio.Agregadas.Should().ContainSingle().Which.ValidadaPorUsuarioId.Should().Be(_gestor);
    }

    [Fact]
    public async Task El_servidor_con_sello_vigente_solo_aplica_una_vez_tras_el_plazo_y_con_cartera()
    {
        _huellaSello = HuellaSelloSeguridad.De("sesion-vigente");
        var pedido = VeredictoEnVentana(Ahora);
        var comando = new MaterializarVeredictosInboundCommand(pedido.Id) { SoloElPedido = true };
        (await Materializar(Ahora.AddSeconds(10)).Handle(comando, default)).Valor.Should().Be(0);
        var despues = Ahora.AddSeconds(11);
        (await Materializar(despues, clienteVisible: Guid.NewGuid()).Handle(comando, default)).Valor.Should().Be(0);
        pedido.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        (await Materializar(despues).Handle(comando, default)).Valor.Should().Be(1);
        (await Materializar(despues).Handle(comando, default)).Valor.Should().Be(0);
        _repositorio.Agregadas.Should().ContainSingle().Which.ValidadaPorUsuarioId.Should().Be(_gestor);
    }

    [Fact]
    public async Task Solo_el_pedido_no_toca_los_demas_vencidos_de_quien_llama()
    {
        _huellaSello = HuellaSelloSeguridad.De("sesion-vigente");
        VeredictoEnVentana(Ahora.AddSeconds(-60));
        var pedido = VeredictoEnVentana(Ahora.AddSeconds(-11));
        var espia = new RegistroEspia();

        await Materializar(Ahora, registrar: espia).Handle(new(pedido.Id) { SoloElPedido = true }, CancellationToken.None);
        espia.Veredictos.Should().Equal(pedido.Id);

        espia.Veredictos.Clear();
        await Materializar(Ahora, registrar: espia).Handle(new() { SoloElPedido = true }, CancellationToken.None);
        espia.Veredictos.Should().BeEmpty("sin pedido no hay ninguno que aplicar");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Solo_el_pedido_exige_que_sea_un_validar_de_quien_llama(bool esRechazo, bool esDeOtro)
    {
        _huellaSello = HuellaSelloSeguridad.De("sesion-vigente");
        var pedido = VeredictoEnVentana(Ahora.AddSeconds(-11), usuario: esDeOtro ? Guid.NewGuid() : null,
            rechazo: esRechazo ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.") : null);
        var espia = new RegistroEspia();

        (await Materializar(Ahora, registrar: espia).Handle(new(pedido.Id) { SoloElPedido = true }, CancellationToken.None))
            .Valor.Should().Be(0);
        espia.Veredictos.Should().BeEmpty();

        await Materializar(Ahora, registrar: espia).Handle(new(pedido.Id), CancellationToken.None);
        espia.Veredictos.Should().Equal([pedido.Id], "control: al leer la cola sí se aplica");
    }

    [Fact]
    public async Task Un_veredicto_pedido_fuera_de_la_cartera_no_se_toma_ni_se_distingue_de_uno_inexistente()
    {
        var ajeno = VeredictoEnVentana(Ahora.AddSeconds(-11));
        var (otro, otroCliente) = (Guid.NewGuid(), Guid.NewGuid());
        var espia = new RegistroEspia();

        foreach (var id in new[] { ajeno.Id, Guid.NewGuid() })
        {
            (await Materializar(Ahora, usuario: otro, clienteVisible: otroCliente, registrar: espia)
                .Handle(new MaterializarVeredictosInboundCommand(id), CancellationToken.None)).Valor.Should().Be(0);
            (await Estado(id, otro, otroCliente)).Should().BeNull();
        }

        espia.Veredictos.Should().BeEmpty();
        (await Estado(ajeno.Id)).Should().Be(EstadoVeredictoInbound.EnVentana, "control: existe y se lee con su cartera");
    }

    [Fact]
    public async Task Un_veredicto_pedido_antes_de_vencer_no_se_toma()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-9));
        var espia = new RegistroEspia();

        await Materializar(Ahora, registrar: espia).Handle(new MaterializarVeredictosInboundCommand(veredicto.Id), CancellationToken.None);

        espia.Veredictos.Should().BeEmpty("el plazo de Deshacer sigue abierto");
    }

    [Fact]
    public async Task Bajo_impersonacion_el_registro_con_veredicto_no_materializa_ni_un_rechazo()
    {
        // La guarda va en el Command que persiste la evidencia, no solo en la cola que lo llama: un rechazo vencido y que dice
        // lo mismo que el Command tampoco se materializa bajo impersonación. Antes de leer el otro Tenant.
        var rechazo = new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee la fecha");
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11), rechazo: rechazo);

        var resultado = await Registrar(usuario: Gestor(), actor: ConImpersonacion, reloj: new RelojFijo(Ahora))
            .Handle(Comando() with { Rechazo = rechazo, VeredictoId = veredicto.Id }, CancellationToken.None);

        resultado.Error.Should().Be(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _repositorio.Agregadas.Should().BeEmpty();
        _lector.Llamadas.Should().BeEmpty();

        // Control: el mismo Command sin impersonación sí lo materializa.
        var sinImpersonar = await Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora))
            .Handle(Comando() with { Rechazo = rechazo, VeredictoId = veredicto.Id }, CancellationToken.None);
        sinImpersonar.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Si_la_apertura_del_archivo_pierde_la_autorizacion_el_veredicto_sigue_en_ventana()
    {
        // Mata tratar la apertura sin fila (fuera del alcance de una autorización aplicable, que puede ser pasajero) como un
        // original sin archivo, que descarta el veredicto para siempre.
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        _lector.AperturaSinAutorizacion = true;

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "se reintenta en la siguiente lectura");
        _orden.Should().NotContain("SaveChanges");

        // Control: con autorización y sin archivo (la fila llega sin referencia) sí es definitivo.
        _lector.AperturaSinAutorizacion = false;
        _lector.Referencia = null;
        await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    [Theory]
    [InlineData("TR_VeredictosInbound_PlazoDeshacer")]
    [InlineData("TR_VeredictosInbound_Terminal")]
    public async Task Si_la_base_rechaza_el_Deshacer_por_el_plazo_o_por_un_estado_terminal_responde_plazo_pasado_y_descarta_el_cambio(
        string restriccion)
    {
        // La lectura no bloquea: el reloj de la base o la materialización pueden ganar entre ella y el guardado.
        var veredicto = VeredictoEnVentana(Ahora);
        _unidad.ExcepcionAlGuardar = new DbUpdateException("rechazado por el disparador", new ErrorDeLaBase("23514", restriccion));

        var resultado = await Deshacer(Ahora.AddSeconds(9)).Handle(new DeshacerVeredictoInboundCommand(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.PlazoPasado);
        _descarte.Veces.Should().Be(1, "el cambio rechazado no queda pendiente en el contexto");
    }

    [Fact]
    public async Task Si_el_guardado_del_Deshacer_choca_por_concurrencia_responde_plazo_pasado_y_descarta_el_cambio()
    {
        // La fila cambió entre la lectura y el guardado (EF no la encuentra como la leyó): ya no está en su ventana.
        var veredicto = VeredictoEnVentana(Ahora);
        _unidad.ExcepcionAlGuardar = new DbUpdateConcurrencyException("la fila cambió");

        var resultado = await Deshacer(Ahora.AddSeconds(9)).Handle(new DeshacerVeredictoInboundCommand(veredicto.Id), CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.PlazoPasado);
        _descarte.Veces.Should().Be(1);
    }

    [Theory]
    // 42501 es la guarda de autoría del disparador: no es un plazo pasado y no se tapa.
    [InlineData("42501", "TR_VeredictosInbound_Autor")]
    // Mata: traducir cualquier 23514. Otras guardas del mismo disparador, un CHECK de la tabla y un 23514 sin nombre.
    [InlineData("23514", "TR_VeredictosInbound_HoraDeshacer")]
    [InlineData("23514", "TR_VeredictosInbound_Congelado")]
    [InlineData("23514", "CK_VeredictosInbound_EstadoCoherente")]
    [InlineData("23514", null)]
    public async Task Un_fallo_de_la_base_que_no_es_del_plazo_no_se_traduce_en_plazo_pasado(string sqlState, string? restriccion)
    {
        var veredicto = VeredictoEnVentana(Ahora);
        _unidad.ExcepcionAlGuardar = new DbUpdateException("otro error", new ErrorDeLaBase(sqlState, restriccion));

        var deshacer = () => Deshacer(Ahora.AddSeconds(1)).Handle(new DeshacerVeredictoInboundCommand(veredicto.Id), CancellationToken.None);

        await deshacer.Should().ThrowAsync<DbUpdateException>();
        _descarte.Veces.Should().Be(0);
    }

    [Fact]
    public async Task La_materializacion_relee_el_veredicto_con_su_fila_bloqueada()
    {
        // Entre la consulta y el bloqueo, otro Gestor CAE lo materializó: la lectura bloqueada lo ve y no deja otra evidencia.
        // Mata leer sin bloqueo al materializar (la lectura ordinaria aún lo veía en ventana).
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        _veredictos.AlBloquear = v => v.Materializar(Guid.NewGuid(), Ahora.UtcDateTime);

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(0);
        _veredictos.Bloqueados.Should().Equal(veredicto.Id);
        _repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_cola_no_vuelve_a_ofrecer_un_par_con_un_veredicto_en_ventana()
    {
        // Mata excluir solo las evidencias: el par reaparecería y su segundo veredicto chocaría con EnVentana.
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-2));

        var conVeredicto = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);
        veredicto.Deshacer(_gestor, Ahora.AddSeconds(-1).UtcDateTime);
        var deshecho = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        conVeredicto.Should().NotContain(p => p.DocumentoOrigenId == _documento && p.ContratoAccesoId == _contrato.Id);
        deshecho.Should().Contain(p => p.DocumentoOrigenId == _documento && p.ContratoAccesoId == _contrato.Id,
            "un veredicto deshecho devuelve el par a la cola");
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task El_descarte_devuelve_el_original_y_solo_avisa_a_quien_lo_valido(
        bool propio, bool rechazo, bool aviso)
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-20), propio ? _gestor : Guid.NewGuid(),
            rechazo: rechazo ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo.") : null);
        veredicto.Descartar(Ahora.UtcDateTime);

        var pendientes = await Cola().Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        pendientes.Should().ContainSingle(p => p.ContratoAccesoId == _contrato.Id && p.DocumentoOrigenId == _documento)
            .Which.ValidacionDescartada.Should().Be(aviso);
    }

    [Fact]
    public async Task La_cola_lee_evidencias_y_veredictos_en_ventana_en_una_sola_lectura()
    {
        // Cada lectura asíncrona de estos dobles es una sentencia con su instantánea, y al acabar la primera otra transacción
        // confirma la materialización del veredicto (deja la evidencia y lo saca de su ventana). Mata leer las evidencias y los
        // veredictos en dos sentencias: la primera no vería la evidencia y la segunda ya no vería el veredicto en ventana.
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-2));
        var materializada = false;
        void MaterializarEnOtraTransaccion()
        {
            if (materializada)
                return;
            materializada = true;
            Materializar(Ahora.AddSeconds(20)).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None).GetAwaiter().GetResult();
        }

        var cola = new ObtenerColaValidacionInboundQueryHandler(_contratos, Alcance(_cliente), new UsuarioConRol("GestorCae"), _lector,
            new EvidenciasEnInstantanea(_repositorio.Agregadas, MaterializarEnOtraTransaccion), new Requisitos.PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, _empresas, _centros,
            new AutorizacionInboundQuePermite(), new VeredictosEnInstantanea(_veredictos.Lista, MaterializarEnOtraTransaccion));

        var pendientes = await cola.Handle(new ObtenerColaValidacionInboundQuery(), CancellationToken.None);

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado, "control: la materialización ocurrió durante la lectura");
        pendientes.Should().NotContain(p => p.DocumentoOrigenId == _documento && p.ContratoAccesoId == _contrato.Id);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_validado_de_otro_Tenant_de_origen_o_con_emision_futura_se_descarta_y_la_cola_continua(bool emisionFutura)
    {
        var documento = Guid.NewGuid();
        var origen = emisionFutura ? _tenantContratista : Guid.NewGuid();
        var fechas = emisionFutura ? FechasDelOriginal with { Emision = DiaDeNegocio.De(Ahora).AddDays(1) } : FechasDelOriginal;
        _lector.Documentos.Add(Documento(documento, soloConclusion: false) with { FechaEmision = fechas.Emision });
        var objeto = new VeredictoInbound.Objeto(_contrato.Id, origen, documento, HuellaDelContenido,
            _tipoFormacion.Id, fechas.Emision, fechas.Vencimiento);
        var antiguo = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, Ahora.AddSeconds(-20).UtcDateTime);
        _veredictos.Lista.Add(antiguo);
        var siguiente = VeredictoEnVentana(Ahora.AddSeconds(-11));

        var comando = Comando(documento: documento) with { VeredictoId = antiguo.Id, FechasVistas = fechas };
        (await Registrar(usuario: Gestor()).Handle(comando, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        _lector.ContratosLeidos.Should().BeEmpty();

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(1);
        antiguo.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        siguiente.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        _repositorio.Agregadas.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(_documento);
    }

    [Fact]
    public async Task Si_otra_lectura_cerro_el_veredicto_se_limpia_el_descarte_y_se_materializa_el_siguiente()
    {
        var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, Guid.NewGuid(), null,
            _tipoFormacion.Id, DiaDeNegocio.De(Ahora).AddDays(1), null);
        _veredictos.Lista.Add(VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, Ahora.AddSeconds(-20).UtcDateTime));
        var siguiente = VeredictoEnVentana(Ahora.AddSeconds(-11));
        _unidad.AlGuardar = () =>
        {
            _unidad.AlGuardar = null;
            throw new DbUpdateException("ya cerrado", new ErrorDeLaBase("23514", "TR_VeredictosInbound_Terminal"));
        };

        var resultado = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        _descarte.Veces.Should().Be(1);
        resultado.Valor.Should().Be(1);
        siguiente.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        siguiente.EvidenciaId.Should().Be(_repositorio.Agregadas.Should().ContainSingle().Which.Id);
    }

    [Theory]
    [InlineData("23514", "TR_VeredictosInbound_PlazoDeshacer")]
    [InlineData("23514", "TR_VeredictosInbound_DescartarEnVentana")]
    [InlineData("23514", "TR_VeredictosInbound_HoraDescartar")]
    [InlineData("23514", null)]
    [InlineData("42501", "TR_VeredictosInbound_Terminal")]
    [InlineData(null, null)]
    public async Task El_descarte_propaga_los_demas_errores_de_la_base(string? sqlState, string? restriccion)
    {
        VeredictoEnVentana(Ahora.AddSeconds(-11), huella: new string('a', 64));
        _unidad.ExcepcionAlGuardar = sqlState is null
            ? new DbUpdateConcurrencyException("conflicto ajeno al veredicto")
            : new DbUpdateException("otro error", new ErrorDeLaBase(sqlState, restriccion));

        var materializar = () => Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (await materializar.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(_unidad.ExcepcionAlGuardar);
        _descarte.Veces.Should().Be(0);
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

        public int LecturasPorId { get; private set; }

        public Task<VeredictoInbound?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken)
        {
            LecturasPorId++;
            return Task.FromResult(Lista.FirstOrDefault(v => v.Id == id));
        }

        public int Relecturas { get; private set; }

        public Task<VeredictoInbound?> ReleerAsync(Guid id, CancellationToken cancellationToken)
        {
            Relecturas++;
            return ObtenerPorIdAsync(id, cancellationToken);
        }

        /// <summary>Los ids leídos con su fila bloqueada, en orden.</summary>
        public List<Guid> Bloqueados { get; } = [];

        /// <summary>Lo que otra transacción confirmó antes de que se concediera el bloqueo: solo lo ve la lectura bloqueada.</summary>
        public Action<VeredictoInbound>? AlBloquear { get; set; }

        public Task<VeredictoInbound?> ObtenerBloqueadoAsync(Guid id, CancellationToken cancellationToken)
        {
            Bloqueados.Add(id);
            var veredicto = Lista.FirstOrDefault(v => v.Id == id);
            if (veredicto is not null)
                AlBloquear?.Invoke(veredicto);
            return Task.FromResult(veredicto);
        }

        public Task AgregarAsync(VeredictoInbound veredicto, CancellationToken cancellationToken)
        {
            Lista.Add(veredicto);
            return Task.CompletedTask;
        }
    }

    private sealed class DescarteContado : IDescarteCambiosPendientes
    {
        public int Veces { get; private set; }
        public void DescartarCambiosPendientes() => Veces++;
    }

    // El error de PostgreSQL tal como llega dentro de DbUpdateException, sin depender del proveedor: el SQLSTATE y, como lo
    // deja Npgsql, el nombre de la restricción en Data.
    private sealed class ErrorDeLaBase : DbException
    {
        private readonly string _sqlState;

        public ErrorDeLaBase(string sqlState, string? restriccion) : base("rechazado por la base")
        {
            _sqlState = sqlState;
            if (restriccion is not null)
                Data[VeredictoInboundErrores.ClaveRestriccion] = restriccion;
        }

        public override string SqlState => _sqlState;
    }

    private sealed class VeredictosQueryContextFalso(List<VeredictoInbound> veredictos) : IVeredictosInboundQueryContext
    {
        public IQueryable<VeredictoInbound> VeredictosInbound => new TestAsyncQueryable<VeredictoInbound>(veredictos.AsQueryable());
    }

    private sealed class EvidenciasEnInstantanea(List<EvidenciaInbound> evidencias, Action despuesDeLeer) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new LecturaEnInstantanea<EvidenciaInbound>(evidencias.AsQueryable(), despuesDeLeer);
    }

    private sealed class VeredictosEnInstantanea(List<VeredictoInbound> veredictos, Action despuesDeLeer) : IVeredictosInboundQueryContext
    {
        public IQueryable<VeredictoInbound> VeredictosInbound => new LecturaEnInstantanea<VeredictoInbound>(veredictos.AsQueryable(), despuesDeLeer);
    }

    // Una lectura asíncrona es una sentencia: se lee entera de una vez (su instantánea) y después se avisa, para que la prueba
    // confirme ahí lo que haría otra transacción. Lo que se compone sobre ella (Where, Select, Concat) sigue siendo una lectura.
    private sealed class LecturaEnInstantanea<T>(IQueryable<T> interna, Action despuesDeLeer) : IOrderedQueryable<T>, IAsyncEnumerable<T>
    {
        public Type ElementType => interna.ElementType;
        public System.Linq.Expressions.Expression Expression => interna.Expression;
        public IQueryProvider Provider => new ProveedorEnInstantanea(interna.Provider, despuesDeLeer);

        public IEnumerator<T> GetEnumerator() => interna.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => interna.GetEnumerator();

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            var instantanea = interna.ToList();
            despuesDeLeer();
            return new TestAsyncEnumerator<T>(instantanea.GetEnumerator());
        }
    }

    private sealed class ProveedorEnInstantanea(IQueryProvider interno, Action despuesDeLeer)
        : Microsoft.EntityFrameworkCore.Query.IAsyncQueryProvider
    {
        public IQueryable CreateQuery(System.Linq.Expressions.Expression expression) =>
            throw new NotSupportedException("Solo consultas genéricas.");

        public IQueryable<TElement> CreateQuery<TElement>(System.Linq.Expressions.Expression expression) =>
            new LecturaEnInstantanea<TElement>(interno.CreateQuery<TElement>(expression), despuesDeLeer);

        public object? Execute(System.Linq.Expressions.Expression expression) => interno.Execute(expression);

        public TResult Execute<TResult>(System.Linq.Expressions.Expression expression) => interno.Execute<TResult>(expression);

        public TResult ExecuteAsync<TResult>(System.Linq.Expressions.Expression expression, CancellationToken cancellationToken = default) =>
            new TestAsyncQueryProvider<object>(interno).ExecuteAsync<TResult>(expression, cancellationToken);
    }

    private sealed class UsuarioFijo(Guid id, string? rol = "GestorCae", string? huellaSello = null) : ICurrentUserService
    {
        public Task<string?> ObtenerHuellaSelloDeLaSesionAsync() => Task.FromResult(huellaSello);
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
