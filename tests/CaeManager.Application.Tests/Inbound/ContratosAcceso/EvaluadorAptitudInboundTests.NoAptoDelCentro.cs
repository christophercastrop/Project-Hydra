using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Un «No apto» vigente es de la persona en el Centro: impide entrar aunque ningún contrato que cuenta exija el certificado
/// (decisión del 2026-11-17, P3, punto 2).
/// </summary>
public sealed partial class EvaluadorAptitudInboundTests
{
    private static readonly DateOnly HoyDelCentro = new(2026, 11, 17);
    private readonly Guid _persona = Guid.NewGuid();

    [Theory]
    [InlineData("retirada la asignación", EstadoAptitudInbound.NoApto)]
    [InlineData("suspendido", EstadoAptitudInbound.NoApto)]
    [InlineData("finalizado", EstadoAptitudInbound.NoApto)]
    [InlineData("sin la actividad que lo pedía", EstadoAptitudInbound.NoApto)]
    [InlineData("vence hoy", EstadoAptitudInbound.NoApto)]
    [InlineData("venció ayer", EstadoAptitudInbound.Apto)]
    [InlineData("venció para el contrato que lo pedía", EstadoAptitudInbound.Apto)]
    [InlineData("rechazado", EstadoAptitudInbound.NoApto)]
    [InlineData("rechazado y corregido", EstadoAptitudInbound.Apto)]
    [InlineData("de otro Tenant TEC", EstadoAptitudInbound.Apto)]
    public async Task Un_No_apto_vigente_del_Centro_bloquea_aunque_ningun_contrato_que_cuenta_pida_el_certificado(
        string caso, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado();
        Dar(_persona, "Pilar Sanjuán", _aptitud,
            caso == "venció para el contrato que lo pedía" ? HoyDelCentro.AddMonths(-13) : new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro,
            venc: caso switch { "vence hoy" => HoyDelCentro, "venció ayer" => HoyDelCentro.AddDays(-1), _ => null },
            tenantOrigen: caso == "de otro Tenant TEC" ? Guid.NewGuid() : null);
        if (caso.StartsWith("rechazado", StringComparison.Ordinal))
        {
            var noApto = _evidencias.Last();
            noApto.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuario, Ahora.UtcDateTime);
            if (caso == "rechazado y corregido")
            {
                Dar(_persona, "Pilar Sanjuán", _aptitud, noApto.FechaEmision, ConclusionAptitud.Apto, otro);
                _evidencias.Last().QueCorrigeA(noApto.Id);
            }
        }
        if (caso == "retirada la asignación")
            _contratos.AsignacionesIndividuales.Single(a => a.ContratoAccesoId == otro.Id).Retirar(_usuario, Ahora.UtcDateTime);
        else if (caso == "finalizado")
            otro.Finalizar(HoyDelCentro.AddDays(-1), HoyDelCentro);
        else
            otro.Suspender();
        if (caso == "sin la actividad que lo pedía")
            _contratos.ListaActividades.Remove(actividad);

        foreach (var filtro in new Guid?[] { _persona, null })
        {
            var evaluacion = await Evaluar(filtro);
            var fila = evaluacion.Trabajadores.Should().ContainSingle().Subject;
            fila.Dto.Estado.Should().Be(esperado);
            fila.Dto.ContratoAccesoId.Should().Be(_contrato.Id, "el que no cuenta no da fila");
            var participacion = _contrato.Participaciones.Single();
            evaluacion.AcreditaParaPermiso(_centro, _persona, _contrato.Id, participacion.Id, participacion.EmpresaContratistaId, HoyDelCentro)
                .Should().Be(esperado == EstadoAptitudInbound.Apto);
            if (esperado != EstadoAptitudInbound.NoApto)
                continue;
            (fila.Dto.Requisito, fila.Dto.Causa, fila.Dto.FechaVencimiento).Should().Be(
                (_aptitud.Nombre, CausaNoAptitudInbound.NoAcreditado, (DateOnly?)null), "ni la conclusión ni la fecha salen");
            var pendiente = fila.Pendientes.Should().ContainSingle().Subject;
            (pendiente.RevelaSalud, pendiente.Vencimiento).Should().Be((true, null), "la portería solo ve el texto genérico");
        }
    }

    [Fact]
    public async Task Para_levantar_el_No_apto_un_mismo_certificado_debe_ser_posterior_y_seguir_vigente()
    {
        var (otro, _) = OtroQuePideElCertificado();
        var emision = new DateOnly(2026, 9, 1);
        Dar(_persona, "Pilar", _aptitud, emision.AddDays(-1), ConclusionAptitud.Apto, otro);
        Dar(_persona, "Pilar", _aptitud, emision, ConclusionAptitud.NoApto, otro);
        Dar(_persona, "Pilar", _aptitud, emision.AddDays(2), ConclusionAptitud.Apto, otro, venc: HoyDelCentro.AddDays(-1));

        var sinRelevo = await Evaluar(_persona);
        sinRelevo.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto,
            "el certificado vigente es anterior y el posterior venció ayer");

        Dar(_persona, "Pilar", _aptitud, emision.AddDays(1), ConclusionAptitud.AptoConRestricciones, otro, venc: HoyDelCentro);
        var conRelevo = await Evaluar(_persona);
        conRelevo.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto,
            "el certificado intermedio cumple ambas condiciones aunque el más reciente haya vencido");
    }

    /// <summary>
    /// «El nuevo manda» (decisión del 2026-12-26), con el contrato que pide el certificado contando o suspendido. La persona entra por
    /// otro que no lo pide, así que solo la frena el «No apto» del 2026-09-01.
    /// </summary>
    [Theory]
    [InlineData("Apto", EstadoAptitudInbound.Apto)]
    [InlineData("Apto con restricciones", EstadoAptitudInbound.Apto)]
    [InlineData("validado en el contrato que no lo pide", EstadoAptitudInbound.Apto)]
    [InlineData("vence hoy", EstadoAptitudInbound.Apto)]
    [InlineData("venció ayer", EstadoAptitudInbound.NoApto)]
    [InlineData("del mismo día", EstadoAptitudInbound.NoApto)]
    [InlineData("anterior", EstadoAptitudInbound.NoApto)]
    [InlineData("entre dos No apto", EstadoAptitudInbound.NoApto)]
    [InlineData("seguido de un No apto ya vencido", EstadoAptitudInbound.NoApto)]
    [InlineData("rechazado", EstadoAptitudInbound.NoApto)]
    [InlineData("de otro tipo", EstadoAptitudInbound.NoApto)]
    [InlineData("de otra persona", EstadoAptitudInbound.NoApto)]
    [InlineData("de otro Tenant TEC", EstadoAptitudInbound.NoApto)]
    [InlineData("de otro Centro", EstadoAptitudInbound.NoApto)]
    [InlineData("subido antes de la reincorporación", EstadoAptitudInbound.NoApto)]
    [InlineData("subido antes de una reincorporación anulada", EstadoAptitudInbound.Apto)]
    public async Task Un_Apto_posterior_y_vigente_levanta_el_No_apto(string caso, EstadoAptitudInbound esperado)
    {
        foreach (var suspendido in new[] { false, true })
        {
            _evidencias.Clear();
            _contratos.ListaContratos.RemoveAll(c => c.Id != _contrato.Id);
            var (otro, _) = OtroQuePideElCertificado();
            var delNoApto = new DateOnly(2026, 9, 1);
            Dar(_persona, "Pilar Sanjuán", _aptitud, delNoApto, ConclusionAptitud.NoApto, otro);
            var tipo = _aptitud;
            var contrato = caso == "validado en el contrato que no lo pide" ? _contrato : otro;
            if (caso == "de otro tipo")
            {
                tipo = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
                    GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
                tipo.EstablecerSoloConclusionAptitud(true);
            }
            if (caso == "de otro Centro")
            {
                contrato = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
                contrato.VincularTenantContratista(_tenantContratista);
                _contratos.ListaContratos.Add(contrato);
            }
            Dar(caso == "de otra persona" ? Guid.NewGuid() : _persona, "Pilar Sanjuán", tipo,
                caso switch { "del mismo día" => delNoApto, "anterior" => delNoApto.AddDays(-1), _ => delNoApto.AddDays(1) },
                caso == "Apto con restricciones" ? ConclusionAptitud.AptoConRestricciones : ConclusionAptitud.Apto, contrato,
                venc: caso switch { "vence hoy" => HoyDelCentro, "venció ayer" => HoyDelCentro.AddDays(-1), _ => null },
                tenantOrigen: caso == "de otro Tenant TEC" ? Guid.NewGuid() : null);
            if (caso == "rechazado")
                _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuario, Ahora.UtcDateTime);
            if (caso is "entre dos No apto" or "seguido de un No apto ya vencido")
                Dar(_persona, "Pilar Sanjuán", _aptitud, delNoApto.AddDays(2), ConclusionAptitud.NoApto, otro,
                    venc: caso == "entre dos No apto" ? null : delNoApto.AddDays(10));
            if (caso.StartsWith("subido antes"))
            {
                otro.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 11, 1));
                otro.RetirarParticipacion(otro.EmpresaContratistaId, HoyDelCentro.AddDays(-2), _usuario, Ahora.UtcDateTime.AddDays(-2));
                var anulada = caso.EndsWith("anulada");
                otro.AnadirParticipacion(otro.EmpresaContratistaId, HoyDelCentro.AddDays(anulada ? 5 : -1), TratamientoRequisitosReingreso.Rechazar,
                    _usuario, Ahora.UtcDateTime.AddDays(-1));
                if (anulada)
                    otro.AnularParticipacion(otro.EmpresaContratistaId, _usuario, Ahora.UtcDateTime);
            }
            if (suspendido)
                otro.Suspender();

            foreach (var filtro in new Guid?[] { _persona, null })
            {
                var fila = (await Evaluar(filtro)).Trabajadores.Single(t => t.Dto.TrabajadorId == _persona).Dto;
                fila.Estado.Should().Be(esperado, $"{caso}, suspendido: {suspendido}");
                fila.FechaVencimiento.Should().NotBe(HoyDelCentro, "la fecha del certificado de otro contrato no sale");
            }
        }
    }

    [Theory]
    [InlineData(null, EstadoAptitudInbound.NoApto)]
    [InlineData("2026-08-01", EstadoAptitudInbound.NoApto)]
    [InlineData("2026-10-02", EstadoAptitudInbound.Apto)]
    public async Task El_Apto_de_otro_contrato_levanta_el_No_apto_pero_no_acredita_en_el_que_pide_el_certificado(
        string? emisionDelPropio, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        Requisito(_plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.DeCentro), _aptitud, ModoVigenciaRequisito.Fija, 12);
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro);
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto, otro);
        if (emisionDelPropio is not null)
            Dar(_persona, "Pilar Sanjuán", _aptitud, DateOnly.Parse(emisionDelPropio), ConclusionAptitud.Apto);
        otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData(ModoVigenciaRequisito.SinVencimiento, null, EstadoAptitudInbound.Apto)]
    [InlineData(ModoVigenciaRequisito.LaPoneElDocumento, null, EstadoAptitudInbound.NoApto)]
    [InlineData(ModoVigenciaRequisito.LaPoneElDocumento, "2026-11-17", EstadoAptitudInbound.Apto)]
    [InlineData(null, null, EstadoAptitudInbound.NoApto)]
    [InlineData(null, "2026-11-17", EstadoAptitudInbound.Apto)]
    [InlineData(null, "2026-11-16", EstadoAptitudInbound.NoApto)]
    public async Task Un_Apto_sin_fecha_solo_levanta_el_No_apto_si_el_requisito_no_vence(
        ModoVigenciaRequisito? modo, string? vencimiento, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        var deActividad = _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.PorActividad);
        _plantillas.Plantillas.Remove(deActividad);
        if (modo is { } elegido)
        {
            var catalogo = new ActividadCatalogo("izado-de-cargas", "Izado de cargas");
            var otra = PlantillaRequisitos.ParaActividad(catalogo);
            Requisito(otra, _aptitud, elegido, null);
            _plantillas.Plantillas.Add(otra);
            _contratos.ListaActividades.Add(ActividadContrato.Anadir(otro.Id, catalogo, _usuario));
        }
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro);
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto, otro,
            venc: vencimiento is null ? null : DateOnly.Parse(vencimiento));
        otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData("lo pide sin bloquear", EstadoAptitudInbound.NoApto)]
    [InlineData("lo pide sin bloquear y ya venció", EstadoAptitudInbound.Apto)]
    [InlineData("no aplica", EstadoAptitudInbound.Apto)]
    public async Task Lo_que_diga_del_certificado_el_contrato_que_cuenta_se_respeta(string caso, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        var requisito = _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.DeCentro).AnadirRequisito(_aptitud, requisitoBase: null,
            new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, caso == "no aplica", null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        if (caso == "no aplica")
            _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
                _contrato.Id, requisito, sujetoId: _persona, "No entra en zona de riesgo", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
                _usuario, vigenteDesde: HoyDelCentro, vigenteHasta: null, hoy: HoyDelCentro));
        Dar(_persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(caso == "lo pide sin bloquear y ya venció" ? -13 : -2),
            ConclusionAptitud.NoApto, otro);
        otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData("con evidencia en los dos", EstadoAptitudInbound.Apto)]
    [InlineData("sin evidencia en el que no lo pide", EstadoAptitudInbound.Apto)]
    [InlineData("sin asignación en el que la exime", EstadoAptitudInbound.NoApto)]
    [InlineData("el No aplica ya acabó", EstadoAptitudInbound.NoApto)]
    [InlineData("el No aplica es de otro requisito", EstadoAptitudInbound.NoApto)]
    public async Task El_No_aplica_de_un_contrato_que_cuenta_vale_aunque_otro_no_pida_el_certificado(
        string caso, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        var pedido = _plantillas.Plantillas.SelectMany(p => p.Requisitos).Single(r =>
            r.TipoDocumentoId == (caso == "el No aplica es de otro requisito" ? _formacion : _aptitud).Id);
        var acabado = caso == "el No aplica ya acabó";
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            otro.Id, pedido, _persona, "No entra en zona de riesgo", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(), _usuario,
            new DateOnly(2026, 11, 1), acabado ? HoyDelCentro.AddDays(-1) : null, new DateOnly(2026, 11, 1)));
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro);
        if (caso == "sin evidencia en el que no lo pide")
            _evidencias.RemoveAll(e => e.ContratoAccesoId == _contrato.Id);
        if (caso == "sin asignación en el que la exime")
            _contratos.AsignacionesIndividuales.Single(a => a.ContratoAccesoId == otro.Id).Retirar(_usuario, Ahora.UtcDateTime);

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData("actividad cerrada", 13, EstadoAptitudInbound.Apto)]
    [InlineData("actividad cerrada", 2, EstadoAptitudInbound.NoApto)]
    [InlineData("actividad anulada", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("requisito retirado", 13, EstadoAptitudInbound.Apto)]
    [InlineData("requisito retirado", 2, EstadoAptitudInbound.NoApto)]
    [InlineData("plantilla retirada", 13, EstadoAptitudInbound.Apto)]
    [InlineData("plantilla retirada", 2, EstadoAptitudInbound.NoApto)]
    [InlineData("inclusión acabada", 13, EstadoAptitudInbound.Apto)]
    [InlineData("inclusión acabada", 2, EstadoAptitudInbound.NoApto)]
    [InlineData("no aplica en el de origen", 13, EstadoAptitudInbound.Apto)]
    [InlineData("vigencia ampliada", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("vigencia acortada", 8, EstadoAptitudInbound.Apto)]
    [InlineData("vigencia acortada", 5, EstadoAptitudInbound.NoApto)]
    [InlineData("vigencia acortada desde sin vencimiento", 8, EstadoAptitudInbound.Apto)]
    [InlineData("vigencia ampliada que ya había acabado", 13, EstadoAptitudInbound.Apto)]
    [InlineData("plantilla sustituida por otra", 13, EstadoAptitudInbound.Apto)]
    [InlineData("contrato finalizado con la vigencia acortada", 8, EstadoAptitudInbound.Apto)]
    [InlineData("contrato finalizado con la vigencia ampliada", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("contrato con fin cumplido y la vigencia ampliada", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("contrato finalizado y después otro requisito más corto", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("contrato finalizado y después otro requisito más corto", 13, EstadoAptitudInbound.Apto)]
    [InlineData("contrato finalizado antes de empezar otra actividad", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("contrato finalizado antes de empezar una inclusión", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("actividad cerrada con una ampliación que acabó con ella", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("retirado con una ampliación acabada", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("retirado antes uno más corto y actividad cerrada", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("retirado antes uno más corto y actividad cerrada", 13, EstadoAptitudInbound.Apto)]
    [InlineData("actividad que aún no ha empezado", 13, EstadoAptitudInbound.NoApto)]
    public async Task Dejar_de_pedir_el_certificado_no_alarga_el_No_apto(string caso, int meses, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado(caso == "vigencia acortada desde sin vencimiento");
        var plantilla = _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.PorActividad);
        var requisito = plantilla.Requisitos.Single();
        var primero = new DateOnly(2026, 11, 1);
        switch (caso)
        {
            case "actividad cerrada":
                CerrarAyer();
                break;
            case "actividad anulada":
            case "actividad que aún no ha empezado":
                var izado = new ActividadCatalogo("izado-de-cargas", "Izado de cargas");
                var futura = ActividadContrato.Anadir(
                    otro, izado, _usuario, HoyDelCentro.AddDays(caso == "actividad anulada" ? -2 : 1), primero);
                if (caso == "actividad anulada")
                    futura.Anular(otro, "Ya no se hará", _usuario, new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc));
                var deIzado = PlantillaRequisitos.ParaActividad(izado);
                Requisito(deIzado, _aptitud, ModoVigenciaRequisito.Fija, 12);
                _plantillas.Plantillas.Remove(plantilla);
                _plantillas.Plantillas.Add(deIzado);
                _contratos.ListaActividades.Remove(actividad);
                _contratos.ListaActividades.Add(futura);
                break;
            case "requisito retirado":
                plantilla.RetirarRequisito(requisito.Id);
                break;
            case "plantilla retirada":
                plantilla.Retirar();
                break;
            case "inclusión acabada":
                _contratos.ListaActividades.Remove(actividad);
                _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Incluir(otro.Id, _aptitud,
                    new AtributosInclusionRequisito(ModoVigenciaRequisito.Fija, 12, 0, true, TiposContratacion.Todos, true,
                        null, AmbitoDocumentoRequisito.GeneralTec),
                    "Trabajos en altura", _usuario, primero, HoyDelCentro.AddDays(-1), primero));
                break;
            case "no aplica en el de origen":
                _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
                    otro.Id, requisito, _persona, "No entra en zona de riesgo", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(), _usuario,
                    primero, null, primero));
                break;
            case "plantilla sustituida por otra":
                plantilla.RetirarRequisito(requisito.Id);
                Requisito(plantilla, _aptitud, ModoVigenciaRequisito.Fija, 12);
                var masLarga = PlantillaRequisitos.ParaCentro(_centro);
                Requisito(masLarga, _aptitud, ModoVigenciaRequisito.Fija, 24);
                masLarga.Retirar();
                _plantillas.Plantillas.Add(masLarga);
                _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
                    otro.Id, plantilla.Requisitos.Single(r => r.Activo), _persona, "No entra en zona de riesgo", "Ana Ruiz",
                    "Directora de PRL", Guid.NewGuid(), _usuario, primero, null, primero));
                break;
            case "retirado antes uno más corto y actividad cerrada":
                var masCorta = PlantillaRequisitos.ParaCentro(_centro);
                Requisito(masCorta, _aptitud, ModoVigenciaRequisito.Fija, 6);
                masCorta.Retirar();
                _plantillas.Plantillas.Add(masCorta);
                CerrarAyer();
                break;
            case "contrato finalizado y después otro requisito más corto":
                plantilla.RetirarRequisito(requisito.Id);
                Requisito(plantilla, _aptitud, ModoVigenciaRequisito.Fija, 6).AnadidoEl(HoyDelCentro);
                otro.Finalizar(HoyDelCentro.AddDays(-1), HoyDelCentro);
                break;
            case "contrato finalizado antes de empezar otra actividad":
                Cerrar(-3);
                var posterior = new ActividadCatalogo("izado-de-cargas", "Izado de cargas");
                var dePosterior = PlantillaRequisitos.ParaActividad(posterior);
                Requisito(dePosterior, _aptitud, ModoVigenciaRequisito.Fija, 6);
                _plantillas.Plantillas.Add(dePosterior);
                _contratos.ListaActividades.Add(ActividadContrato.Anadir(otro, posterior, _usuario, HoyDelCentro, primero));
                otro.Finalizar(HoyDelCentro.AddDays(-1), HoyDelCentro);
                break;
            case "contrato finalizado antes de empezar una inclusión":
                Cerrar(-3);
                _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Incluir(otro.Id, _aptitud,
                    new AtributosInclusionRequisito(ModoVigenciaRequisito.Fija, 6, 0, true, TiposContratacion.Todos, true, null,
                        AmbitoDocumentoRequisito.GeneralTec),
                    "Trabajos en altura", _usuario, HoyDelCentro, null, primero));
                otro.Finalizar(HoyDelCentro.AddDays(-1), HoyDelCentro);
                break;
            case "actividad cerrada con una ampliación que acabó con ella":
                _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(otro.Id, requisito, _aptitud,
                    new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 24, null, null), "Trabajos en altura", _usuario,
                    primero, HoyDelCentro.AddDays(-3), primero));
                Cerrar(-3);
                break;
            case "retirado con una ampliación acabada":
                _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(otro.Id, requisito, _aptitud,
                    new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 24, null, null), "Trabajos en altura", _usuario,
                    primero, HoyDelCentro.AddDays(-5), primero));
                plantilla.RetirarRequisito(requisito.Id);
                break;
            case "contrato finalizado con la vigencia acortada":
            case "contrato finalizado con la vigencia ampliada":
            case "contrato con fin cumplido y la vigencia ampliada":
                var ayer = HoyDelCentro.AddDays(-1);
                _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(otro.Id, requisito, _aptitud,
                    new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, caso.EndsWith("acortada") ? 6 : 24, null, null),
                    "Trabajos en altura", _usuario, primero, ayer, primero));
                if (caso.StartsWith("contrato finalizado"))
                    otro.Finalizar(ayer, HoyDelCentro);
                else
                    otro.Actualizar(ayer, CambioNotasContrato.Conservar, _usuario, new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc));
                break;
            default:
                _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(otro.Id, requisito, _aptitud,
                    new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, caso.StartsWith("vigencia acortada") ? 6 : 24, null, null),
                    "Trabajos en altura", _usuario, primero,
                    caso == "vigencia ampliada que ya había acabado" ? HoyDelCentro.AddDays(-5) : null, primero));
                CerrarAyer();
                break;
        }
        Dar(_persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(-meses), ConclusionAptitud.NoApto, otro);
        if (!caso.StartsWith("contrato finalizado"))
            otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);

        void CerrarAyer() => Cerrar(-1);
        void Cerrar(int dias) => actividad.Cerrar(otro, HoyDelCentro.AddDays(dias), "Fin de los trabajos", _usuario,
            HoyDelCentro.AddDays(dias).ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));
    }

    /// <summary>
    /// La Actividad que pedía el certificado por 12 meses acabó hace siete días y otra, ayer. Lo que se añade a la plantilla de la
    /// segunda solo cuenta si llegó a pedirse. Si no se sabe, no basta para que el «No apto» caduque; sí un «Apto» posterior.
    /// </summary>
    [Theory]
    [InlineData("añadido hoy", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("añadido hoy", 13, EstadoAptitudInbound.Apto)]
    [InlineData("añadido hoy y más largo", 13, EstadoAptitudInbound.Apto)]
    [InlineData("añadido hoy y retirado", 13, EstadoAptitudInbound.Apto)]
    [InlineData("añadido hoy con el contrato acabado", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("añadido hoy sin que antes lo pidiera nadie", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("equivalencia ya retirada de uno añadido hoy, sin que antes lo pidiera nadie", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("añadido el último día", 8, EstadoAptitudInbound.Apto)]
    [InlineData("añadido el último día", 5, EstadoAptitudInbound.NoApto)]
    [InlineData("se pide hoy", 8, EstadoAptitudInbound.Apto)]
    [InlineData("sin saber cuándo se añadió ninguno", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió ninguno", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el único", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el único", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el único, y ya retirado", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el único, con un Apto posterior", 13, EstadoAptitudInbound.Apto)]
    [InlineData("sin saber cuándo se añadió el único, con un Apto posterior ya vencido", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el único, con un Apto anterior", 13, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el único, que se pide hoy", 13, EstadoAptitudInbound.Apto)]
    [InlineData("sin saber cuándo se añadió el último", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el último", 13, EstadoAptitudInbound.Apto)]
    [InlineData("sin saber cuándo se añadió el que tenía la equivalencia ya retirada", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("sin saber cuándo se añadió el que acabó antes", 8, EstadoAptitudInbound.Apto)]
    [InlineData("ya existía al guardarse la fecha y consta que se añadió el último día", 8, EstadoAptitudInbound.Apto)]
    [InlineData("ya existía al guardarse la fecha y consta que se añadió después, sin otro", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("equivalencia en el que acabó después", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("equivalencia en el que acabó después", 13, EstadoAptitudInbound.Apto)]
    [InlineData("equivalencia añadida hoy, sin que antes lo pidiera nadie", 8, EstadoAptitudInbound.NoApto)]
    [InlineData("equivalencia añadida hoy tras retirar otra, sin que antes lo pidiera nadie", 5, EstadoAptitudInbound.NoApto)]
    [InlineData("equivalencia de siempre en el que acabó después", 8, EstadoAptitudInbound.Apto)]
    public async Task Un_requisito_solo_cuenta_para_el_No_apto_desde_que_se_anadio(string caso, int meses, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado();
        var primera = _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.PorActividad);
        var primero = primera.Requisitos.Single();
        var izado = new ActividadCatalogo("izado-de-cargas", "Izado de cargas");
        var segunda = PlantillaRequisitos.ParaActividad(izado);
        _plantillas.Plantillas.Add(segunda);
        var otraActividad = ActividadContrato.Anadir(otro, izado, _usuario, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
        _contratos.ListaActividades.Add(otraActividad);
        Cerrar(actividad, -7);
        if (caso is not ("se pide hoy" or "sin saber cuándo se añadió el único, que se pide hoy" or "añadido hoy con el contrato acabado"))
            Cerrar(otraActividad, -1);

        var ayer = HoyDelCentro.AddDays(-1);
        switch (caso)
        {
            case "añadido hoy y más largo":
                Nuevo(HoyDelCentro, 24);
                break;
            case "añadido hoy y retirado":
                segunda.RetirarRequisito(Nuevo(HoyDelCentro, 24).Id);
                break;
            case "añadido hoy sin que antes lo pidiera nadie":
                Nuevo(HoyDelCentro);
                _plantillas.Plantillas.Remove(primera);
                break;
            case "equivalencia ya retirada de uno añadido hoy, sin que antes lo pidiera nadie":
                Equivalencia(HoyDelCentro).Retirar();
                _plantillas.Plantillas.Remove(primera);
                break;
            case "añadido el último día":
                Nuevo(ayer);
                break;
            case "sin saber cuándo se añadió ninguno":
                Nuevo(HoyDelCentro, conocida: false);
                primero.AnadidoEl(HoyDelCentro, conocida: false);
                break;
            case "sin saber cuándo se añadió el único":
            case "sin saber cuándo se añadió el único, con un Apto posterior":
            case "sin saber cuándo se añadió el único, con un Apto posterior ya vencido":
            case "sin saber cuándo se añadió el único, con un Apto anterior":
                primero.AnadidoEl(HoyDelCentro, conocida: false);
                break;
            case "sin saber cuándo se añadió el único, y ya retirado":
                primero.AnadidoEl(HoyDelCentro, conocida: false);
                primera.RetirarRequisito(primero.Id);
                break;
            case "sin saber cuándo se añadió el único, que se pide hoy":
                Nuevo(HoyDelCentro, conocida: false);
                _plantillas.Plantillas.Remove(primera);
                break;
            case "sin saber cuándo se añadió el último":
                Nuevo(HoyDelCentro, conocida: false);
                break;
            case "sin saber cuándo se añadió el que tenía la equivalencia ya retirada":
                Equivalencia(HoyDelCentro, conocida: false).Retirar();
                _plantillas.Plantillas.Remove(primera);
                break;
            case "sin saber cuándo se añadió el que acabó antes":
                Nuevo(ayer);
                primero.AnadidoEl(HoyDelCentro, conocida: false);
                break;
            case "ya existía al guardarse la fecha y consta que se añadió el último día":
                Nuevo(ayer).AnadidoEl(ayer, migrado: HoyDelCentro);
                break;
            case "ya existía al guardarse la fecha y consta que se añadió después, sin otro":
                Nuevo(ayer).AnadidoEl(HoyDelCentro, migrado: ayer);
                _plantillas.Plantillas.Remove(primera);
                break;
            case "equivalencia en el que acabó después":
                Equivalencia(new DateOnly(2026, 1, 1));
                break;
            case "equivalencia añadida hoy, sin que antes lo pidiera nadie":
                Equivalencia(new DateOnly(2026, 1, 1));
                _plantillas.Plantillas.Remove(primera);
                break;
            case "equivalencia añadida hoy tras retirar otra, sin que antes lo pidiera nadie":
                var requisito = Equivalencia(new DateOnly(2026, 1, 1)).RequisitoId;
                var retirada = EquivalenciaDocumental.Crear(_aptitud, segunda.Requisitos.Single(r => r.Id == requisito));
                retirada.Retirar();
                typeof(CaeManager.Domain.Common.EntidadBase).GetProperty("CreadoEnUtc")!
                    .SetValue(retirada, HoyDelCentro.ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));
                _plantillasConsulta.Equivalencias.Add(retirada);
                _plantillas.Plantillas.Remove(primera);
                break;
            case "equivalencia de siempre en el que acabó después":
                typeof(CaeManager.Domain.Common.EntidadBase).GetProperty("CreadoEnUtc")!
                    .SetValue(Equivalencia(new DateOnly(2026, 1, 1)), new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc));
                break;
            default:
                Nuevo(HoyDelCentro);
                break;
        }
        var delNoApto = HoyDelCentro.AddMonths(-meses);
        Dar(_persona, "Pilar Sanjuán", _aptitud, delNoApto, ConclusionAptitud.NoApto, otro);
        if (caso.Contains("con un Apto"))
            Dar(_persona, "Pilar Sanjuán", _aptitud, caso.EndsWith("anterior") ? delNoApto.AddDays(-1) : HoyDelCentro.AddMonths(-3),
                ConclusionAptitud.Apto, otro, venc: caso.EndsWith("vencido") ? ayer : null);
        if (caso == "añadido hoy con el contrato acabado")
            otro.Finalizar(ayer, HoyDelCentro);
        else
            otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);

        void Cerrar(ActividadContrato a, int dias) => a.Cerrar(otro, HoyDelCentro.AddDays(dias), "Fin de los trabajos", _usuario,
            HoyDelCentro.AddDays(dias).ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));

        RequisitoPlantilla Nuevo(DateOnly dia, int vigencia = 6, bool conocida = true) =>
            Requisito(segunda, _aptitud, ModoVigenciaRequisito.Fija, vigencia).AnadidoEl(dia, conocida);

        EquivalenciaDocumental Equivalencia(DateOnly dia, bool conocida = true)
        {
            var otroTipo = Requisito(segunda, Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
                GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud), ModoVigenciaRequisito.Fija, 6);
            otroTipo.AnadidoEl(dia, conocida);
            var equivalencia = EquivalenciaDocumental.Crear(_aptitud, otroTipo);
            typeof(CaeManager.Domain.Common.EntidadBase).GetProperty("CreadoEnUtc")!
                .SetValue(equivalencia, HoyDelCentro.ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));
            _plantillasConsulta.Equivalencias.Add(equivalencia);
            return equivalencia;
        }
    }

    [Theory]
    [InlineData(true, false, false, EstadoAptitudInbound.NoApto)]
    [InlineData(true, true, false, EstadoAptitudInbound.NoApto)]
    [InlineData(false, false, false, EstadoAptitudInbound.Apto)]
    [InlineData(false, true, false, EstadoAptitudInbound.Apto)]
    [InlineData(false, false, true, EstadoAptitudInbound.Apto)]
    public async Task El_No_apto_del_equivalente_bloquea_hasta_retirar_la_equivalencia(
        bool activa, bool actividadCerrada, bool laRetiroElQueCuenta, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado();
        var equivalente = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        equivalente.EstablecerSoloConclusionAptitud(true);
        if (laRetiroElQueCuenta)
        {
            _contratos.ListaActividades.Remove(actividad);
            var izado = new ActividadCatalogo("izado-de-cargas", "Izado de cargas");
            _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, izado, _usuario));
            var delQueCuenta = PlantillaRequisitos.ParaActividad(izado);
            Requisito(delQueCuenta, _aptitud, ModoVigenciaRequisito.Fija, 12);
            _plantillas.Plantillas.RemoveAll(p => p.Tipo == TipoPlantillaRequisitos.PorActividad);
            _plantillas.Plantillas.Add(delQueCuenta);
            Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        }
        var requisito = _plantillas.Plantillas.SelectMany(p => p.Requisitos).Single(r => r.TipoDocumentoId == _aptitud.Id);
        var equivalencia = EquivalenciaDocumental.Crear(equivalente, requisito);
        _plantillasConsulta.Equivalencias.Add(equivalencia);
        if (!activa)
            equivalencia.Retirar();
        if (actividadCerrada)
            actividad.Cerrar(otro, HoyDelCentro.AddDays(-1), "Fin de los trabajos", _usuario,
                new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc));
        Dar(_persona, "Pilar Sanjuán", equivalente, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro);
        otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData(false, false, EstadoAptitudInbound.Apto)]
    [InlineData(true, false, EstadoAptitudInbound.NoApto)]
    [InlineData(true, true, EstadoAptitudInbound.Apto)]
    public async Task El_No_aplica_alcanza_al_equivalente_salvo_que_se_pidiera_por_si_mismo(
        bool porSiMismo, bool anadidoDespues, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        var equivalente = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        equivalente.EstablecerSoloConclusionAptitud(true);
        var requisito = _plantillas.Plantillas.SelectMany(p => p.Requisitos).Single(r => r.TipoDocumentoId == _aptitud.Id);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(equivalente, requisito));
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            otro.Id, requisito, _persona, "No entra en zona de riesgo", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(), _usuario,
            new DateOnly(2026, 11, 1), null, new DateOnly(2026, 11, 1)));
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        var origen = OtroContratoDelCentro();
        if (porSiMismo)
        {
            var izado = new ActividadCatalogo("izado-de-cargas", "Izado de cargas");
            var deIzado = PlantillaRequisitos.ParaActividad(izado);
            var propio = Requisito(deIzado, equivalente, ModoVigenciaRequisito.Fija, 12);
            _plantillas.Plantillas.Add(deIzado);
            var suya = ActividadContrato.Anadir(origen.Id, izado, _usuario);
            _contratos.ListaActividades.Add(suya);
            if (anadidoDespues)
            {
                propio.AnadidoEl(HoyDelCentro);
                suya.Cerrar(origen, HoyDelCentro.AddDays(-1), "Fin de los trabajos", _usuario,
                    new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc));
            }
        }
        Dar(_persona, "Pilar Sanjuán", equivalente, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, origen);
        origen.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData(true, EstadoAptitudInbound.Apto)]
    [InlineData(false, EstadoAptitudInbound.NoApto)]
    public async Task Un_contrato_que_no_exige_nada_deja_entrar_por_si_solo_si_identifica_a_la_persona(
        bool conAceptadaEnEl, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        _plantillas.Plantillas.RemoveAll(p => p.Tipo == TipoPlantillaRequisitos.DeCentro);
        if (!conAceptadaEnEl)
            _evidencias.Clear();
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1), contrato: otro);

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Fact]
    public async Task La_prevision_no_revela_que_el_Apto_que_levanta_el_No_apto_vence_antes()
    {
        var (otro, _) = OtroQuePideElCertificado();
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro);
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto, otro, venc: HoyDelCentro.AddDays(2));
        otro.Suspender();

        var resultado = (await Prever(7))!;

        resultado.ConAptitudHoy.Should().Be(1);
        resultado.PrimerasPerdidas.Should().BeEmpty("la fecha de un requisito de salud no se deduce de la previsión");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_No_apto_que_hoy_bloquea_no_da_relevo_en_la_prevision(bool enCorreccion)
    {
        var (otro, _) = OtroQuePideElCertificado();
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro, venc: HoyDelCentro.AddDays(2));
        if (enCorreccion)
            _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuario, Ahora.UtcDateTime);
        otro.Suspender();

        var resultado = (await Prever(7))!;

        resultado.ConAptitudHoy.Should().Be(0);
        resultado.PrimerasPerdidas.Should().BeEmpty("la fecha de un requisito de salud no se deduce de la previsión");
    }

    [Theory]
    [InlineData("vence hoy", true)]
    [InlineData("venció ayer", false)]
    [InlineData("levantado desde otro contrato", false)]
    public async Task Un_No_apto_en_correccion_solo_identifica_a_la_persona_mientras_la_bloquea(string caso, bool bloquea)
    {
        // Nadie pide nada: con cualquier identidad, la persona saldría Apto.
        _plantillas.Plantillas.Clear();
        NoAptoRechazado(caso);

        var evaluacion = await Evaluar(_persona);

        evaluacion.Trabajadores.Select(t => t.Dto.Estado).Should().Equal(bloquea ? [EstadoAptitudInbound.NoApto] : []);
        evaluacion.Identidades.Should().HaveCount(bloquea ? 1 : 0);
        var participacion = _contrato.Participaciones.Single();
        evaluacion.AcreditaParaPermiso(_centro, _persona, _contrato.Id, participacion.Id, participacion.EmpresaContratistaId, HoyDelCentro)
            .Should().BeFalse();

        // Con una Aceptada anterior, la identidad es siempre la suya, aunque el «No apto» se validara después.
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        var formacion = _evidencias.Last();
        FijarAceptacion(formacion, new(2026, 6, 2));

        evaluacion = await Evaluar(_persona);

        evaluacion.Trabajadores.Single().Dto.Estado.Should().Be(bloquea ? EstadoAptitudInbound.NoApto : EstadoAptitudInbound.Apto);
        evaluacion.Identidades[(_persona, _contrato.Id)].Id.Should().Be(formacion.Id);
    }

    private void NoAptoRechazado(string caso)
    {
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto,
            venc: caso switch { "vence hoy" => HoyDelCentro, "venció ayer" => HoyDelCentro.AddDays(-1), _ => null });
        _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuario, Ahora.UtcDateTime);
        if (caso != "levantado desde otro contrato")
            return;
        var otro = OtroContratoDelCentro();
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto, otro, venc: HoyDelCentro.AddYears(1));
        otro.Suspender();
    }

    /// <summary>
    /// Un requisito del que no consta cuándo se añadió no acorta el «No apto», pero tampoco lo alarga más allá de lo que duraría si
    /// no existiera: la fecha del papel o lo que pidió, con fecha, el contrato propio.
    /// </summary>
    [Theory]
    [InlineData(8, -1, null, EstadoAptitudInbound.Apto)]
    [InlineData(8, 1, null, EstadoAptitudInbound.NoApto)]
    [InlineData(13, 1, null, EstadoAptitudInbound.NoApto)]
    [InlineData(13, null, 6, EstadoAptitudInbound.Apto)]
    [InlineData(8, null, 6, EstadoAptitudInbound.NoApto)]
    [InlineData(13, null, 24, EstadoAptitudInbound.NoApto)]
    public async Task Un_requisito_sin_fecha_no_alarga_el_No_apto_mas_que_si_no_existiera(
        int meses, int? venceElPapelEn, int? pedidoPorElPropio, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado();
        _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.PorActividad).Requisitos.Single()
            .AnadidoEl(HoyDelCentro, conocida: false);
        Cerrar(otro, actividad, -7);
        if (pedidoPorElPropio is { } vigencia)
        {
            var izado = new ActividadCatalogo("izado-de-cargas", "Izado de cargas");
            var plantilla = PlantillaRequisitos.ParaActividad(izado);
            _plantillas.Plantillas.Add(plantilla);
            Requisito(plantilla, _aptitud, ModoVigenciaRequisito.Fija, vigencia).AnadidoEl(new DateOnly(2026, 1, 1));
            var propia = ActividadContrato.Anadir(_contrato, izado, _usuario, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
            _contratos.ListaActividades.Add(propia);
            Cerrar(_contrato, propia, -1);
        }
        Dar(_persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(-meses), ConclusionAptitud.NoApto, otro,
            venc: venceElPapelEn is { } dias ? HoyDelCentro.AddDays(dias) : null);
        otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);

        void Cerrar(ContratoAcceso contrato, ActividadContrato a, int dias) => a.Cerrar(contrato, HoyDelCentro.AddDays(dias),
            "Fin de los trabajos", _usuario, HoyDelCentro.AddDays(dias).ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));
    }

    /// <summary>El «Apto» posterior que sigue vigente por la fecha de su papel vale aunque el requisito sin fecha lo diera por vencido.</summary>
    [Theory]
    [InlineData(20, 1, EstadoAptitudInbound.Apto)]
    [InlineData(20, -1, EstadoAptitudInbound.NoApto)]
    [InlineData(20, null, EstadoAptitudInbound.NoApto)]
    public async Task Con_un_requisito_sin_fecha_el_Apto_posterior_vale_hasta_la_fecha_de_su_papel(
        int meses, int? venceElAptoEn, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado();
        _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.PorActividad).Requisitos.Single()
            .AnadidoEl(HoyDelCentro, conocida: false);
        actividad.Cerrar(otro, HoyDelCentro.AddDays(-7), "Fin de los trabajos", _usuario,
            HoyDelCentro.AddDays(-7).ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc));
        Dar(_persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(-meses), ConclusionAptitud.NoApto, otro);
        Dar(_persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(-13), ConclusionAptitud.Apto, otro,
            venc: venceElAptoEn is { } dias ? HoyDelCentro.AddDays(dias) : null);
        otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    /// <summary>La persona, en regla en el contrato de la prueba, que no pide el certificado, y asignada en otro del Centro que sí.</summary>
    private (ContratoAcceso Otro, ActividadContrato Actividad) OtroQuePideElCertificado(bool sinVencimiento = false)
    {
        var catalogo = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var delCentro = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(delCentro, _formacion, ModoVigenciaRequisito.Fija, 12);
        var deActividad = PlantillaRequisitos.ParaActividad(catalogo);
        Requisito(deActividad, _aptitud, sinVencimiento ? ModoVigenciaRequisito.SinVencimiento : ModoVigenciaRequisito.Fija, sinVencimiento ? null : 12);
        _plantillas.Plantillas.Clear();
        _plantillas.Plantillas.AddRange([delCentro, deActividad]);
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        var otro = OtroContratoDelCentro();
        var actividad = ActividadContrato.Anadir(otro, catalogo, _usuario, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
        _contratos.ListaActividades.Add(actividad);
        return (otro, actividad);
    }
}
