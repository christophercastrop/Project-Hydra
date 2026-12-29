using System.Text.Json;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// La portería nombra el reconocimiento médico cuando es lo que falta (decisión del 2026-12-24, que cambia en parte D-1): solo con
/// «no autorizado», solo donde está encendido y sin la causa.
/// </summary>
public partial class ComprobarCredencialTests
{
    private static readonly RequisitoPendienteDto Generico = new(null, null, null, null, ConsulteACoordinacion: true);
    private static readonly RequisitoPendienteDto Reconocimiento =
        new(null, null, null, null, ConsulteACoordinacion: false) { EsReconocimientoMedico = true };

    // Nulo en las demás pruebas: sin encender, la portería responde como antes de la decisión.
    private DisponibilidadReconocimientoMedicoEnPorteria? _reconocimientoMedico;

    private void Encender() => _reconocimientoMedico = new("Development", () => "true", () => null);

    [Theory]
    [InlineData("vencido")]
    [InlineData("vencido con restricciones")]
    [InlineData("no apto")]
    [InlineData("no apto y vencido")]
    [InlineData("no apto en otro contrato suspendido")]
    [InlineData("subido sin validar")]
    [InlineData("rechazado")]
    [InlineData("apto rechazado con otro sin validar")]
    [InlineData("dos niveles")]
    public async Task Falte_por_lo_que_falte_la_respuesta_es_la_misma_que_sin_subir(string caso)
    {
        Encender();
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var sinSubir = await ComprobarOk(Token());

        switch (caso)
        {
            case "vencido": Dar(_aptitud, new DateOnly(2024, 1, 1), ConclusionAptitud.Apto); break;
            case "vencido con restricciones": Dar(_aptitud, new DateOnly(2024, 1, 1), ConclusionAptitud.AptoConRestricciones); break;
            case "no apto": Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto); break;
            case "no apto y vencido": Dar(_aptitud, new DateOnly(2024, 1, 1), ConclusionAptitud.NoApto, venc: new DateOnly(2025, 1, 1)); break;
            case "no apto en otro contrato suspendido":
                Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
                var suspendido = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
                suspendido.VincularTenantContratista(_tenantContratista);
                suspendido.Suspender();
                _contratos.ListaContratos.Add(suspendido);
                Dar(_aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.NoApto, contrato: suspendido);
                break;
            case "subido sin validar": SubirAptitudSinValidar(); break;
            case "rechazado": Rechazar(Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto)); break;
            case "apto rechazado con otro sin validar":
                Rechazar(Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto));
                SubirAptitudSinValidar();
                break;
            case "dos niveles":
                var delCliente = PlantillaRequisitos.ParaExigenciasDe(_cliente);
                delCliente.AnadirRequisito(_aptitud, requisitoBase: null, new AtributosRequisito(
                    OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 6, null, true, null, DestinatarioRequisito.Todos,
                    TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
                _plantillas.Plantillas.Add(delCliente);
                break;
        }

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequisitosPendientes.Should().Equal(Reconocimiento);
        JsonSerializer.Serialize(dto).Should().Be(JsonSerializer.Serialize(sinSubir), "campo a campo: la portería no recibe la causa");
        _trazas.Filas.Select(f => f.DatosDespues).Should().OnlyContain(d => d == "{\"Resultado\":\"NoAutorizado\"}",
            "la traza tampoco dice qué requisito faltaba");
    }

    [Fact]
    public async Task Sale_una_vez_y_siempre_al_final_detras_de_los_demas_y_de_la_entrada_generica()
    {
        Encender();
        // Por nombre, los dos de salud irían antes que «Formación…»: ese hueco diría cuáles son.
        var electrica = Tipo("Formación en riesgo eléctrico", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        Requisito(electrica);
        Requisito(Tipo("Cuestionario médico previo", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud));
        Dar(_formacion, new DateOnly(2025, 10, 1));

        var dto = await ComprobarOk(Token());

        dto.RequisitosPendientes.Select(r => r.Requisito).Should().Equal(_formacion.Nombre, electrica.Nombre, null, null);
        dto.RequisitosPendientes.Skip(2).Should().Equal(Generico, Reconocimiento);
        JsonSerializer.Serialize(dto).Should().NotContain(_aptitud.Nombre).And.NotContain("Cuestionario", "el nombre del tipo no se envía");
    }

    [Theory]
    [InlineData("Reconocimiento médico")]
    [InlineData("Certificado de aptitud médica")]
    public async Task Un_tipo_de_salud_sin_la_marca_del_certificado_sigue_en_la_generica_se_llame_como_se_llame(string nombre)
    {
        Encender();
        _delCentro.RetirarRequisito(_delCentro.Requisitos.Single(r => r.TipoDocumentoId == _aptitud.Id).Id);
        Requisito(Tipo(nombre, GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud));
        Dar(_formacion, new DateOnly(2026, 6, 1));

        (await ComprobarOk(Token())).RequisitosPendientes.Should().Equal(Generico);
    }

    [Fact]
    public async Task Otro_requisito_que_el_certificado_de_aptitud_acredita_o_bloquea_sigue_en_la_generica()
    {
        Encender();
        ArchivarEquivalenteMedico();
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto);

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
        dto.RequisitosPendientes.Should().Equal([Generico], "el requisito es otro: solo revela salud por su equivalente");
    }

    [Fact]
    public async Task En_tolerancia_o_con_todo_en_regla_no_se_nombra()
    {
        Encender();
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.AptoConRestricciones);
        var formacion = Dar(_formacion, new DateOnly(2025, 11, 10)); // venció el 10/11/2026, con 15 días de tolerancia

        var enTolerancia = await ComprobarOk(Token());
        enTolerancia.Resultado.Should().Be(ResultadoComprobacionCredencial.AutorizadoEnTolerancia);
        enTolerancia.RequisitosPendientes.Should().ContainSingle().Which.Requisito.Should().Be(_formacion.Nombre);

        _evidencias.Remove(formacion);
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var enRegla = await ComprobarOk(Token());
        enRegla.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        enRegla.RequisitosPendientes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Production", "true", "staging", true)]
    [InlineData("Development", "true", null, true)]
    [InlineData("Development", "true", "otro", true)]
    [InlineData("Production", "true", "produccion", false)]
    [InlineData("Development", "true", "produccion", false)]
    [InlineData("Production", "true", null, false)]
    [InlineData("Production", "true", "otro", false)]
    [InlineData("Production", "false", "staging", false)]
    [InlineData("Production", null, "staging", false)]
    [InlineData("Development", null, null, false)]
    public async Task Donde_esta_apagado_la_porteria_ve_lo_de_antes(string entorno, string? opcion, string? despliegue, bool encendido)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var esperada = ProyeccionEsperada(completa: false);
        JsonSerializer.Serialize(await ComprobarOk(Token())).Should().Be(esperada);

        _reconocimientoMedico = new(entorno, () => opcion, () => despliegue);
        var dto = await ComprobarOk(Token());

        dto.RequisitosPendientes.Should().Equal(encendido ? Reconocimiento : Generico);
        if (!encendido)
            JsonSerializer.Serialize(dto).Should().Be(esperada);
    }

    [Fact]
    public async Task Con_un_contrato_apto_y_otro_sin_completar_avisa_sin_decir_que_le_falta_al_segundo()
    {
        Encender();
        EnRegla();
        var otro = ContratoAcceso.Crear(_cliente, _centro, _contrato.EmpresaContratistaId, new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(otro);
        _contratos.SembrarAsignacion(otro, _tenantContratista, _trabajador);
        Dar(_formacion, new DateOnly(2026, 6, 1), contrato: otro);

        var dto = await ComprobarOk(Token());

        (dto.Resultado, dto.OtroContratoSinCompletar).Should().Be((ResultadoComprobacionCredencial.Autorizado, true));
        dto.RequisitosPendientes.Should().BeEmpty("ni siquiera el reconocimiento médico, aunque esté encendido");
    }

    [Fact]
    public async Task La_proyeccion_completa_del_Gestor_CAE_no_cambia()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var gestor = ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound);
        var esperada = ProyeccionEsperada(completa: true);
        JsonSerializer.Serialize(await ComprobarOk(Token(), gestor)).Should().Be(esperada);

        Encender();
        var dto = await ComprobarOk(Token(), gestor);

        dto.ProyeccionCompleta.Should().BeTrue();
        dto.RequisitosPendientes.Should().ContainSingle().Which.EsReconocimientoMedico.Should().BeFalse();
        JsonSerializer.Serialize(dto).Should().Be(esperada);
    }

    private string ProyeccionEsperada(bool completa) => JsonSerializer.Serialize(new
    {
        Resultado = ResultadoComprobacionCredencial.NoAutorizado,
        ProyeccionCompleta = completa,
        Nombre = "Pilar Sanjuán Aznar",
        DocumentoIdentidad = completa ? "12345678Z" : "****678Z",
        EmpresaContratistaId = _contrato.EmpresaContratistaId,
        EmpresaContratista = "Montajes Moncayo S.L.",
        FechaMaxima = (DateOnly?)null,
        RequisitosPendientes = new[]
        {
            new
            {
                Requisito = completa ? _aptitud.Nombre : null,
                SujetoDelRequisito = completa ? SujetoDelRequisitoInbound.Trabajador : (SujetoDelRequisitoInbound?)null,
                Estado = completa ? EstadoRequisitoPendiente.NoAcreditado : (EstadoRequisitoPendiente?)null,
                FechaVencimiento = (DateOnly?)null,
                ConsulteACoordinacion = !completa,
                EsReconocimientoMedico = false
            }
        },
        TrabajadorId = completa ? _trabajador : (Guid?)null,
        ContratoAccesoId = completa ? _contrato.Id : (Guid?)null,
        SoloSalida = false,
        RequiereReemision = false,
        LimiteContractualDelPase = (DateOnly?)null,
        CaducidadQr = FechaMaxima,
        OtroContratoSinCompletar = false,
        DentroDesdeUtc = (DateTime?)null,
        EntradaAbiertaId = (Guid?)null
    });

    private void SubirAptitudSinValidar() => _indice.Filas.Add(PendienteValidacionInbound.Indexar(
        new(_contrato.Id, Guid.NewGuid()), _trabajador, _aptitud.Id, Ahora.UtcDateTime, Ahora.UtcDateTime));

    private void Rechazar(EvidenciaInbound evidencia) =>
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.", _portero, Ahora.UtcDateTime);
}
