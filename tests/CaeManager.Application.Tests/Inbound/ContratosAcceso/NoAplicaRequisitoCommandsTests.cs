using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// B-16: marcar y editar un «No aplica» sobre un requisito de un contrato de acceso. Vale desde hoy (Q11), nunca en N1, uno
/// solo vigente por requisito y sujeto (Q12), retirar es editar con fin hoy (D-23) y la autoridad es la del contrato: sin la
/// capacidad o fuera de cartera no se toca nada. Los datos son ficticios.
/// </summary>
public class NoAplicaRequisitoCommandsTests
{
    // Martes 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Hoy = new(2026, 11, 17);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _contratos = new();
    private readonly ContratosAccesoQueryContextFalso _contratosConsulta = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly ExcepcionesFalsas _excepciones;
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _formacion;
    private readonly TipoDocumento _prevencion;
    private readonly RequisitoPlantilla _convenio;
    private readonly RequisitoPlantilla _legal;
    private readonly Documento _respaldo;

    public NoAplicaRequisitoCommandsTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _excepciones = new ExcepcionesFalsas(_plantillasConsulta.Excepciones);
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.Agregar(_contrato);
        _contratosConsulta.ListaContratos.Add(_contrato);

        _formacion = Tipo("Carné de operador de plataforma elevadora");
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _convenio = Requisito(plantilla, _formacion, OrigenRequisito.Convenio);
        _prevencion = Tipo("Formación en prevención del puesto");
        _legal = Requisito(plantilla, _prevencion, OrigenRequisito.LegalN1);
        _plantillas.Plantillas.Add(plantilla);

        // El respaldo es un Documento del Cliente empresarial del contrato, que es quien autoriza la excepción.
        _respaldo = Documento.DeEmpresa(_cliente, Guid.NewGuid(), new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "respaldo.pdf");
        _documentos.ListaDocumentos.Add(_respaldo);
    }

    // ── Marcar ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Marcar_tras_la_retirada_falla_aunque_el_Trabajador_siga_asignado_a_otro_contrato()
    {
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);
        var peticion = Peticion(_convenio, trabajador);
        _contratos.Asignados.Remove((_contrato.Id, trabajador));
        _contratos.Asignados.Add((Guid.NewGuid(), trabajador));

        var resultado = await Marcar().Handle(peticion, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.TrabajadorNoAsignado.Codigo);
        _transaccion.Deshechas.Should().Be(1);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_sobre_un_requisito_N2_crea_el_No_aplica_vigente_desde_hoy()
    {
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);

        var resultado = await Marcar().Handle(Peticion(_convenio, trabajador), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        var excepcion = _plantillasConsulta.Excepciones.Should().ContainSingle().Subject;
        excepcion.Id.Should().Be(resultado.Valor);
        excepcion.ContratoAccesoId.Should().Be(_contrato.Id);
        excepcion.RequisitoId.Should().Be(_convenio.Id);
        excepcion.NivelOrigenRequisito.Should().Be(NivelExigencia.N2);
        excepcion.SujetoId.Should().Be(trabajador);
        excepcion.VigenteDesde.Should().Be(Hoy, "vale solo desde que se marca (Q11)");
        excepcion.VigenteHasta.Should().BeNull();
        excepcion.DocumentoRespaldoId.Should().Be(_respaldo.Id);
        excepcion.MarcadoPorUsuarioId.Should().Be(_usuario);
        _contratos.Bloqueados.Should().Equal([_contrato.Id], "el contrato se lee bloqueado frente al cierre");
        _unitOfWork.VecesGuardado.Should().Be(1);
        _transaccion.Confirmadas.Should().Be(1);
    }

    private sealed class AutorizacionAlDiaSiguiente(RelojAjustable reloj) : IAutorizacionInbound
    {
        public async Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            await Task.Yield();
            reloj.Ahora = reloj.Ahora.AddSeconds(2);
            return true;
        }
    }

    [Fact]
    public async Task Si_cambia_el_dia_durante_la_autorizacion_se_revisa_el_inicio_antes_de_marcar()
    {
        var reloj = new RelojAjustable { Ahora = new DateTimeOffset(2026, 11, 17, 22, 59, 59, TimeSpan.Zero) };
        var peticion = Peticion(_convenio, _contratos.AsignarTrabajador(_contrato.Id)) with { DesdeMostrado = Hoy };

        var resultado = await Marcar(reloj: reloj, autorizacion: new AutorizacionAlDiaSiguiente(reloj))
            .Handle(peticion, CancellationToken.None);

        resultado.Error.Codigo.Should().Be("NoAplicaRequisito.DiaCambiado");
        _plantillasConsulta.Excepciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_reintento_de_marcar_despues_de_la_medianoche_guarda_el_dia_de_la_peticion()
    {
        // 23:59:59 del 17/11 en Madrid; el segundo intento es a las 00:00:01 del 18.
        var reloj = new RelojAjustable { Ahora = new DateTimeOffset(2026, 11, 17, 22, 59, 59, TimeSpan.Zero) };
        var transaccion = new TransaccionQueRepite(() =>
        {
            _plantillasConsulta.Excepciones.Clear();
            reloj.Ahora = reloj.Ahora.AddSeconds(2);
        });
        var peticion = Peticion(_convenio, _contratos.AsignarTrabajador(_contrato.Id));

        var resultado = await Marcar(reloj: reloj, transaccion: transaccion).Handle(peticion, CancellationToken.None);

        DiaDeNegocio.Hoy(reloj).Should().Be(Hoy.AddDays(1), "el segundo intento ya es del día siguiente");
        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        var excepcion = _plantillasConsulta.Excepciones.Should().ContainSingle().Subject;
        excepcion.Id.Should().Be(resultado.Valor);
        excepcion.VigenteDesde.Should().Be(Hoy, "vale desde el día en que se pidió");
        _unitOfWork.VecesGuardado.Should().Be(2);
    }

    /// <summary>
    /// El primer intento sí llegó a guardarse, aunque no se supo, y otra persona lo retiró con fin ese mismo día. El reintento
    /// del día siguiente responde duplicado: no abre otro que deje sin efecto la retirada.
    /// </summary>
    [Fact]
    public async Task Un_reintento_de_marcar_despues_de_la_medianoche_no_reabre_el_que_otra_persona_retiro()
    {
        var reloj = new RelojAjustable { Ahora = new DateTimeOffset(2026, 11, 17, 22, 59, 59, TimeSpan.Zero) };
        var transaccion = new TransaccionQueRepite(() =>
        {
            var guardado = _plantillasConsulta.Excepciones.Single();
            guardado.Editar(guardado.Motivo, guardado.AutorizadoPorNombre, guardado.AutorizadoPorCargo, guardado.DocumentoRespaldoId,
                guardado.VigenteDesde, Hoy, Hoy);
            reloj.Ahora = reloj.Ahora.AddSeconds(2);
        });

        var resultado = await Marcar(reloj: reloj, transaccion: transaccion).Handle(Peticion(_convenio, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.Duplicado.Codigo);
        _plantillasConsulta.Excepciones.Should().ContainSingle().Which.VigenteHasta.Should().Be(Hoy);
    }

    /// <summary>
    /// E05a: el cierre confirma mientras Marcar o Editar esperan el bloqueo del contrato; lo leen cerrado, responden
    /// ContratoCerrado y no guardan. Sin el bloqueo lo habrían leído abierto, antes del cierre.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_cierre_que_confirma_durante_la_espera_del_bloqueo_impide_marcar_o_ampliar(bool editar)
    {
        Result resultado;
        if (editar)
        {
            var existente = Existente(new DateOnly(2026, 11, 2));
            _contratos.CierreMientrasEspera = c => c.Finalizar(Hoy, Hoy);
            resultado = await Editar().Handle(Edicion(existente, Hoy.AddDays(30)), CancellationToken.None);
            existente.VigenteHasta.Should().BeNull();
        }
        else
        {
            _contratos.CierreMientrasEspera = c => c.Finalizar(Hoy, Hoy);
            resultado = await Marcar().Handle(Peticion(_convenio, Guid.NewGuid()), CancellationToken.None);
            _plantillasConsulta.Excepciones.Should().BeEmpty();
        }

        resultado.Error.Should().Be(NoAplicaRequisitoErrores.ContratoCerrado);
        _contratos.Bloqueados.Should().Equal([_contrato.Id]);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Marcar_sobre_un_requisito_legal_N1_falla_sin_guardar()
    {
        var resultado = await Marcar().Handle(Peticion(_legal, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.NoPermitido("").Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_un_segundo_No_aplica_vigente_sobre_el_mismo_requisito_y_sujeto_falla()
    {
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);
        (await Marcar().Handle(Peticion(_convenio, trabajador), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var repetido = await Marcar().Handle(Peticion(_convenio, trabajador), CancellationToken.None);
        var otroTrabajador = await Marcar().Handle(Peticion(_convenio, _contratos.AsignarTrabajador(_contrato.Id)), CancellationToken.None);
        var todoElContrato = await Marcar().Handle(Peticion(_convenio, null), CancellationToken.None);
        var repetidoTodoElContrato = await Marcar().Handle(Peticion(_convenio, null), CancellationToken.None);

        repetido.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.Duplicado.Codigo);
        otroTrabajador.EsExitoso.Should().BeTrue("el sujeto es otro (Q12)");
        todoElContrato.EsExitoso.Should().BeTrue("todo el contrato es otro sujeto que un Trabajador concreto");
        repetidoTodoElContrato.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.Duplicado.Codigo);
        _plantillasConsulta.Excepciones.Should().HaveCount(3);
    }

    [Fact]
    public async Task Marcar_tras_uno_vencido_sobre_el_mismo_sujeto_se_admite()
    {
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, _convenio, trabajador, "Obra anterior", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario,
            new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), new DateOnly(2026, 10, 1)));

        var resultado = await Marcar().Handle(Peticion(_convenio, trabajador), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
    }

    [Fact]
    public async Task Marcar_que_choca_con_la_exclusion_por_periodo_responde_el_duplicado_y_deshace_la_transaccion()
    {
        // Otra petición simultánea guardó antes el mismo requisito y sujeto: esta pasó la lectura de Q12 y choca al guardar.
        _unitOfWork.ExcepcionAlGuardar = Solape();

        var resultado = await Marcar().Handle(Peticion(_convenio, _contratos.AsignarTrabajador(_contrato.Id)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.Duplicado.Codigo);
        _transaccion.Deshechas.Should().Be(1);
        _transaccion.Confirmadas.Should().Be(0);
    }

    [Fact]
    public async Task Marcar_con_otro_error_de_base_no_lo_responde_como_duplicado()
    {
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("único", new ExcepcionPostgres("23505"));

        var marcar = () => Marcar().Handle(Peticion(_convenio, null), CancellationToken.None);

        await marcar.Should().ThrowAsync<DbUpdateException>();
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Editar_que_choca_con_la_exclusion_por_periodo_responde_el_duplicado_y_deshace_la_transaccion()
    {
        var excepcion = Existente(Hoy);
        _unitOfWork.ExcepcionAlGuardar = Solape();

        var resultado = await Editar().Handle(Edicion(excepcion, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.Duplicado.Codigo);
        _transaccion.Deshechas.Should().Be(1);
        _transaccion.Confirmadas.Should().Be(0);
    }

    [Fact]
    public async Task Marcar_con_un_respaldo_que_no_existe_falla_sin_guardar()
    {
        var resultado = await Marcar().Handle(Peticion(_convenio, null) with { DocumentoRespaldoId = Guid.NewGuid() }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RespaldoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Theory]
    [InlineData("de un Trabajador")]
    [InlineData("de otra Empresa")]
    [InlineData("de otro Cliente empresarial")]
    public async Task Marcar_con_un_respaldo_que_no_es_del_Cliente_empresarial_del_contrato_responde_como_si_no_existiera(string caso)
    {
        // Un Documento del mismo Tenant fuera de lo que autoriza el contrato (p. ej. un certificado de aptitud de un Trabajador).
        var ajeno = caso switch
        {
            "de un Trabajador" => Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca),
            "de otra Empresa" => Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "otro.pdf"),
            _ => Documento.DeCliente(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "otro.pdf"),
        };
        _documentos.ListaDocumentos.Add(ajeno);

        var resultado = await Marcar().Handle(Peticion(_convenio, null) with { DocumentoRespaldoId = ajeno.Id }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RespaldoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_con_un_respaldo_anclado_al_Cliente_empresarial_del_contrato_por_ClienteId_se_admite()
    {
        // Un Documento de ámbito Cliente del mismo Cliente empresarial del contrato (p. ej. el acta firmada por su PRL).
        var deCliente = Documento.DeCliente(_cliente, Guid.NewGuid(), new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "acta.pdf");
        _documentos.ListaDocumentos.Add(deCliente);

        var resultado = await Marcar().Handle(Peticion(_convenio, null) with { DocumentoRespaldoId = deCliente.Id }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _plantillasConsulta.Excepciones.Should().ContainSingle().Which.DocumentoRespaldoId.Should().Be(deCliente.Id);
    }

    [Theory]
    [InlineData("sustituido")]
    [InlineData("eliminado")]
    public async Task Marcar_con_un_respaldo_que_no_es_un_Documento_operativo_responde_como_si_no_existiera(string caso)
    {
        if (caso == "sustituido")
            Sustituir(_respaldo);
        else
            _respaldo.MarcarComoEliminado(_usuario);

        var resultado = await Marcar().Handle(Peticion(_convenio, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RespaldoNoEncontrado.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_un_requisito_de_una_plantilla_fuera_de_cartera_responde_como_si_no_existiera()
    {
        // Gestor CAE con el Cliente empresarial del contrato en cartera, pero no su Centro: ve el contrato y no la plantilla del
        // Centro, aunque esa plantilla alcance al contrato.
        var sinElCentro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()]);
        var conElCentro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro]);

        var resultado = await Marcar(sinElCentro).Handle(Peticion(_convenio, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo);
        NadaGuardado();
        (await Marcar(conElCentro).Handle(Peticion(_convenio, null), CancellationToken.None))
            .EsExitoso.Should().BeTrue("con el Centro en cartera ve la plantilla de su Centro");
    }

    [Fact]
    public async Task Marcar_sobre_un_Trabajador_con_un_No_aplica_vigente_en_otro_contrato_se_admite()
    {
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            Guid.NewGuid(), _convenio, trabajador, "Otra obra", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario, Hoy, null, Hoy));

        var resultado = await Marcar().Handle(Peticion(_convenio, trabajador), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("Q12 compara dentro del mismo contrato");
        _plantillasConsulta.Excepciones.Should().HaveCount(2);
    }

    [Fact]
    public async Task Marcar_a_las_23_30_UTC_vale_desde_el_dia_de_negocio_de_Madrid()
    {
        // 23:30 UTC del 17/11 son las 00:30 del 18/11 en Madrid: el día de negocio ya es el 18, y uno retirado con fin el 17
        // ya no está vigente.
        var reloj = new RelojFijo(new DateTimeOffset(2026, 11, 17, 23, 30, 0, TimeSpan.Zero));
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, _convenio, trabajador, "Obra anterior", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario,
            new DateOnly(2026, 11, 2), Hoy, new DateOnly(2026, 11, 2)));

        var resultado = await Marcar(reloj: reloj).Handle(Peticion(_convenio, trabajador), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _plantillasConsulta.Excepciones.Single(e => e.Id == resultado.Valor).VigenteDesde.Should().Be(Hoy.AddDays(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Marcar_sin_usuario_actual_falla_sin_guardar(bool idVacio)
    {
        var usuarioActual = new CurrentUserServiceFalso(idVacio ? Guid.Empty : null);

        var resultado = await Marcar(usuarioActual: usuarioActual).Handle(Peticion(_convenio, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.SinUsuario.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Editar_en_un_contrato_cancelado_falla_sin_cambiar_nada()
    {
        var excepcion = Existente(Hoy);
        _contrato.Cancelar(new DateOnly(2025, 12, 1), tieneActividad: false);

        var resultado = await Editar().Handle(Edicion(excepcion, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.ContratoCerrado.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }
    [Fact]
    public async Task Editar_con_un_respaldo_nuevo_que_no_existe_falla_sin_cambiar_nada()
    {
        var excepcion = Existente(Hoy);

        var resultado = await Editar().Handle(Edicion(excepcion, Hoy) with { DocumentoRespaldoId = Guid.NewGuid() }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.RespaldoNoEncontrado.Codigo);
        excepcion.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Marcar_en_un_contrato_cancelado_falla_sin_guardar()
    {
        _contrato.Cancelar(new DateOnly(2025, 12, 1), tieneActividad: false);

        var resultado = await Marcar().Handle(Peticion(_convenio, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.ContratoCerrado.Codigo);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_sin_la_capacidad_se_deniega_sin_leer_ni_guardar()
    {
        var resultado = await Marcar(autorizacion: new AutorizacionInboundQueNiega()).Handle(Peticion(_convenio, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        _documentos.LecturasDeDocumentos.Should().Be(0);
        NadaGuardado();
    }

    [Fact]
    public async Task Marcar_fuera_de_cartera_responde_no_encontrado_sin_guardar()
    {
        var resultado = await Marcar(FueraDeCartera()).Handle(Peticion(_convenio, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ContratoAccesoErrores.NoEncontrado.Codigo);
        NadaGuardado();
    }

    // ── Editar y retirar ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Actividad anulada")]
    [InlineData("plantilla retirada")]
    [InlineData("requisito retirado")]
    public async Task Editar_revalida_el_requisito_tras_el_bloqueo_y_no_amplia_un_No_aplica_que_ya_no_sale(string cambio)
    {
        var soldadura = new ActividadCatalogo("soldadura-b16", "Soldadura");
        var actividad = cambio == "Actividad anulada"
            ? ActividadContrato.Anadir(_contrato, soldadura, _usuario, Hoy.AddDays(1), Hoy)
            : ActividadContrato.Anadir(_contrato.Id, soldadura, _usuario);
        _contratosConsulta.ListaActividades.Add(actividad);
        var plantilla = PlantillaRequisitos.ParaActividad(soldadura);
        var requisito = Requisito(plantilla, _formacion, OrigenRequisito.Convenio);
        _plantillas.Agregar(plantilla);
        var excepcion = ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, null, "Tarea prevista", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario,
            Hoy, Hoy.AddDays(7), Hoy);
        _plantillasConsulta.Excepciones.Add(excepcion);

        var editar = Editar();
        if (cambio != "Actividad anulada")
        {
            // Un cierre con último día conserva el requisito incluso después de ese día.
            actividad.Cerrar(_contrato, Hoy.AddDays(-1), "Tarea terminada", _usuario, Ahora.AddDays(-1).UtcDateTime);
            var control = await editar.Handle(Edicion(excepcion, Hoy.AddDays(10)), CancellationToken.None);
            control.EsExitoso.Should().BeTrue(control.Error.Mensaje);
            excepcion.VigenteHasta.Should().Be(Hoy.AddDays(10));
        }

        var guardados = _unitOfWork.VecesGuardado;
        var lectura = await Consulta().Handle(new ObtenerRequisitosNoAplicaContratoQuery(_contrato.Id), CancellationToken.None);
        var leido = lectura!.Requisitos.Single(r => r.RequisitoId == requisito.Id).NoAplica.Single();
        _contratos.CierreMientrasEspera = cambio switch
        {
            "Actividad anulada" => contrato => actividad.Anular(contrato, "Se cancela la tarea", _usuario, Ahora.UtcDateTime),
            "plantilla retirada" => _ => plantilla.Retirar(),
            "requisito retirado" => _ => plantilla.RetirarRequisito(requisito.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(cambio))
        };

        var resultado = await editar.Handle(
            Edicion(excepcion, Hoy.AddDays(30)) with { Version = leido.Version, Motivo = "Ampliación" }, CancellationToken.None);

        resultado.Error.Should().Be(NoAplicaRequisitoErrores.NoEncontrado);
        excepcion.Motivo.Should().Be(leido.Motivo);
        excepcion.VigenteHasta.Should().Be(leido.VigenteHasta);
        excepcion.Version.Should().Be(leido.Version);
        _unitOfWork.VecesGuardado.Should().Be(guardados);
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Editar_con_fin_hoy_lo_retira_y_conserva_el_inicio()
    {
        var excepcion = Existente(new DateOnly(2026, 11, 2));

        var resultado = await Editar().Handle(Edicion(excepcion, Hoy), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        excepcion.VigenteHasta.Should().Be(Hoy);
        excepcion.VigenteDesde.Should().Be(new DateOnly(2026, 11, 2), "editar no cambia desde cuándo vale (Q11)");
        excepcion.EstaVigente(Hoy.AddDays(1)).Should().BeFalse("retirado con fin hoy, mañana ya no vale (D-23)");
        _contratos.Bloqueados.Should().Equal([_contrato.Id], "el contrato se lee bloqueado frente al cierre");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Editar_un_No_aplica_vencido_falla_sin_guardar()
    {
        var vencido = ExcepcionRequisito.Marcar(
            _contrato.Id, _convenio, null, "Obra anterior", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario,
            new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), new DateOnly(2026, 10, 1));
        _plantillasConsulta.Excepciones.Add(vencido);

        var resultado = await Editar().Handle(Edicion(vencido, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.NoPermitido("").Codigo);
        vencido.VigenteHasta.Should().Be(new DateOnly(2026, 10, 31));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_sin_cambios_responde_SinCambios_sin_guardar()
    {
        var excepcion = Existente(Hoy);

        var resultado = await Editar().Handle(
            new EditarNoAplicaRequisitoCommand(excepcion.Id, excepcion.Version, excepcion.Motivo, excepcion.AutorizadoPorNombre,
                excepcion.AutorizadoPorCargo, excepcion.DocumentoRespaldoId, excepcion.VigenteHasta),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ContratoAccesoErrores.SinCambios.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_conserva_un_respaldo_ya_sustituido_sin_revalidarlo()
    {
        var excepcion = Existente(Hoy);
        Sustituir(_respaldo);

        var resultado = await Editar().Handle(Edicion(excepcion, Hoy), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        excepcion.DocumentoRespaldoId.Should().Be(_respaldo.Id);
        excepcion.VigenteHasta.Should().Be(Hoy);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Editar_con_una_version_obsoleta_responde_conflicto_sin_cambiar_nada()
    {
        var excepcion = Existente(Hoy);

        var resultado = await Editar().Handle(Edicion(excepcion, Hoy) with { Version = Guid.NewGuid() }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        excepcion.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_sin_la_capacidad_se_deniega_sin_cambiar_nada()
    {
        var excepcion = Existente(Hoy);

        var resultado = await Editar(autorizacion: new AutorizacionInboundQueNiega()).Handle(Edicion(excepcion, Hoy), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        excepcion.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_fuera_de_cartera_responde_no_encontrado_sin_cambiar_nada()
    {
        var excepcion = Existente(Hoy);

        var resultado = await Editar(FueraDeCartera()).Handle(Edicion(excepcion, Hoy), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.NoEncontrado.Codigo);
        excepcion.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Aptitud ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_requisito_obligatorio_con_No_aplica_vigente_para_todo_el_contrato_deja_de_bloquear()
    {
        // Pilar acredita el requisito legal y no el de convenio.
        var pilar = Guid.NewGuid();
        _contratosConsulta.SembrarAsignacion(_contrato, _contrato.TenantContratistaId!.Value, pilar);
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _contrato.TenantContratistaId!.Value, Guid.NewGuid(), Guid.NewGuid()),
            _prevencion.Id, new EvidenciaInbound.Sujeto(pilar, "Pilar Sanjuán Aznar", "12345678Z"),
            new DateOnly(2026, 6, 1), null, soloConclusionAptitud: false, null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), _usuario, Ahora.UtcDateTime));

        var antes = (await EvaluarAptitud()).Trabajadores.Single(t => t.Dto.TrabajadorId == pilar).Dto;
        (await Marcar().Handle(Peticion(_convenio, null), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var despues = (await EvaluarAptitud()).Trabajadores.Single(t => t.Dto.TrabajadorId == pilar).Dto;

        antes.Estado.Should().Be(EstadoAptitudInbound.NoApto, "sin el carné, el requisito obligatorio bloquea");
        despues.Estado.Should().Be(EstadoAptitudInbound.Apto, "un «No aplica» vigente cuenta como cumplido (Q13, DL 2026-11-26)");
    }

    // ── Apoyo ────────────────────────────────────────────────────────────────────────

    private readonly List<EvidenciaInbound> _evidencias = [];

    private MarcarNoAplicaRequisitoCommandHandler Marcar(
        AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null, TimeProvider? reloj = null,
        ICurrentUserService? usuarioActual = null, ITransaccionDeComando? transaccion = null) =>
        new(_contratos, _excepciones, _plantillasConsulta, _contratosConsulta, _documentos, alcance ?? new AlcanceDatosServiceFalso(),
            transaccion ?? _transaccion, _unitOfWork, usuarioActual ?? new CurrentUserServiceFalso(_usuario), reloj ?? new RelojFijo(Ahora),
            autorizacion ?? new AutorizacionInboundQuePermite());

    private ObtenerRequisitosNoAplicaContratoQueryHandler Consulta(
        AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null) =>
        new(_contratosConsulta, _plantillasConsulta, _tipos, alcance ?? new AlcanceDatosServiceFalso(), new RelojFijo(Ahora),
            autorizacion ?? new AutorizacionInboundQuePermite(), _documentos, new CatalogoBaseQueryContextFalso());

    private EditarNoAplicaRequisitoCommandHandler Editar(AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null)
    {
        alcance ??= new AlcanceDatosServiceFalso();
        autorizacion ??= new AutorizacionInboundQuePermite();
        return new(_excepciones, _contratos, _documentos, alcance, _transaccion, _unitOfWork,
            new RelojFijo(Ahora), autorizacion, new EmisorRequisitosNoAplica(Consulta(alcance, autorizacion)));
    }

    private static DbUpdateException Solape() => new("exclusión", new ExcepcionPostgres("23P01"));

    private AlcanceDatosServiceFalso FueraDeCartera() => new(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);

    private MarcarNoAplicaRequisitoCommand Peticion(RequisitoPlantilla requisito, Guid? sujeto) =>
        new(_contrato.Id, requisito.Id, sujeto, "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL", _respaldo.Id);

    private EditarNoAplicaRequisitoCommand Edicion(ExcepcionRequisito excepcion, DateOnly? hasta) =>
        new(excepcion.Id, excepcion.Version, "Cambio de tarea", "Ana Ruiz", "Directora de PRL", _respaldo.Id, hasta);

    private ExcepcionRequisito Existente(DateOnly desde)
    {
        var excepcion = ExcepcionRequisito.Marcar(
            _contrato.Id, _convenio, Guid.NewGuid(), "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL",
            _respaldo.Id, _usuario, desde, null, desde);
        _plantillasConsulta.Excepciones.Add(excepcion);
        return excepcion;
    }

    // Una versión nueva del mismo Documento ocupa su lugar: el anterior deja de ser operativo.
    private void Sustituir(Documento documento)
    {
        var nuevo = Documento.DeEmpresa(_cliente, documento.TipoDocumentoId, new DateOnly(2026, 11, 10), VigenciaDocumento.NoCaduca, "respaldo-v2.pdf");
        _documentos.ListaDocumentos.Add(nuevo);
        documento.SustituirPor(nuevo, MotivoSustitucionDocumento.SubidaNueva, Ahora.UtcDateTime);
    }

    private void NadaGuardado()
    {
        _plantillasConsulta.Excepciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private async Task<EvaluacionAptitudCentro> EvaluarAptitud()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var evaluador = new EvaluadorAptitudInbound(
            _contratosConsulta, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso());
        return await evaluador.EvaluarAsync(_centro, null, CancellationToken.None);
    }

    private TipoDocumento Tipo(string nombre)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    // Un requisito legal o de convenio adopta uno del catálogo base de su nivel.
    private static RequisitoPlantilla Requisito(PlantillaRequisitos plantilla, TipoDocumento tipo, OrigenRequisito origen) =>
        plantilla.AnadirRequisito(tipo, new RequisitoBase(
                $"b16-{origen.ToString().ToLowerInvariant()}", $"Base {origen}", "Norma", origen == OrigenRequisito.LegalN1 ? NivelExigencia.N1 : NivelExigencia.N2),
            new AtributosRequisito(
            origen, ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));

    private sealed class ExcepcionesFalsas(List<ExcepcionRequisito> excepciones) : IExcepcionRequisitoRepository
    {
        public Task<ExcepcionRequisito?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(excepciones.FirstOrDefault(e => e.Id == id));

        public void Agregar(ExcepcionRequisito excepcion) => excepciones.Add(excepcion);
    }

    private sealed class AutorizacionInboundQueNiega : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class ExcepcionPostgres(string sqlState) : DbException
    {
        public override string? SqlState { get; } = sqlState;
    }

    private sealed class RelojAjustable : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; }

        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    /// <summary>Repite la operación entera, como la estrategia de reintentos cuando se pierde la respuesta al confirmar.</summary>
    private sealed class TransaccionQueRepite(Action entreIntentos) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            await operacion(cancellationToken);
            entreIntentos();
            return await operacion(cancellationToken);
        }
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}

internal sealed class EmisorRequisitosNoAplica(ObtenerRequisitosNoAplicaContratoQueryHandler consulta) : ISender
{
    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
        request is ObtenerRequisitosNoAplicaContratoQuery lectura
            ? (Task<TResponse>)(object)consulta.Handle(lectura, cancellationToken)
            : throw new NotSupportedException();

    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
        throw new NotSupportedException();

    public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
