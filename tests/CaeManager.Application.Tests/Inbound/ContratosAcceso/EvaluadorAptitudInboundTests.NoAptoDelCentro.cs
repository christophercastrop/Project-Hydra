using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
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
    [InlineData("con un apto posterior", EstadoAptitudInbound.NoApto)]
    [InlineData("vence hoy", EstadoAptitudInbound.NoApto)]
    [InlineData("venció ayer", EstadoAptitudInbound.Apto)]
    [InlineData("venció para el contrato que lo pedía", EstadoAptitudInbound.Apto)]
    [InlineData("rechazado", EstadoAptitudInbound.Apto)]
    [InlineData("de otro Tenant TEC", EstadoAptitudInbound.Apto)]
    public async Task Un_No_apto_vigente_del_Centro_bloquea_aunque_ningun_contrato_que_cuenta_pida_el_certificado(
        string caso, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado();
        Dar(_persona, "Pilar Sanjuán", _aptitud,
            caso == "venció para el contrato que lo pedía" ? HoyDelCentro.AddMonths(-13) : new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro,
            venc: caso switch { "vence hoy" => HoyDelCentro, "venció ayer" => HoyDelCentro.AddDays(-1), _ => null },
            tenantOrigen: caso == "de otro Tenant TEC" ? Guid.NewGuid() : null);
        if (caso == "rechazado")
            _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuario, Ahora.UtcDateTime);
        if (caso == "con un apto posterior")
            Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto, otro);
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
                Requisito(plantilla, _aptitud, ModoVigenciaRequisito.Fija, 6);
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
    [InlineData(false, EstadoAptitudInbound.Apto)]
    [InlineData(true, EstadoAptitudInbound.NoApto)]
    public async Task El_No_aplica_alcanza_al_equivalente_salvo_que_se_pidiera_por_si_mismo(bool porSiMismo, EstadoAptitudInbound esperado)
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
            Requisito(deIzado, equivalente, ModoVigenciaRequisito.Fija, 12);
            _plantillas.Plantillas.Add(deIzado);
            _contratos.ListaActividades.Add(ActividadContrato.Anadir(origen.Id, izado, _usuario));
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
    public async Task El_No_apto_que_hoy_bloquea_no_da_relevo_en_la_prevision()
    {
        var (otro, _) = OtroQuePideElCertificado();
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro, venc: HoyDelCentro.AddDays(2));
        otro.Suspender();

        var resultado = (await Prever(7))!;

        resultado.ConAptitudHoy.Should().Be(0);
        resultado.PrimerasPerdidas.Should().BeEmpty("la fecha de un requisito de salud no se deduce de la previsión");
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
