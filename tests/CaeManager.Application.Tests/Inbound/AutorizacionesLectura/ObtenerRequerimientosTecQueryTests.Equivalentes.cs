using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

/// <summary>
/// Un requerimiento cubierto por un documento de un tipo que ese Tenant TCE declara equivalente. Los niveles que cubre un
/// documento ya decidido se simulan aquí. La lectura actual de la base todavía no los aporta.
/// </summary>
public partial class ObtenerRequerimientosTecQueryTests
{
    private const string Pedido = "Curso de trabajos en altura";
    private const string Equivalente = "Formación en altura";

    private readonly TipoDocumento _curso = new(Pedido, null, false, 3, AmbitoAplicacion.Trabajador,
        sensibilidad: SensibilidadDocumental.DatosPersonales);
    private readonly TipoDocumento _prl = new("Formación PRL", null, false, 4, AmbitoAplicacion.Trabajador,
        sensibilidad: SensibilidadDocumental.DatosPersonales);

    private EquivalenciasRequerimientosTec? _equivalencias;

    private void ActivarEquivalencias()
    {
        _equivalencias = new(true);
        _veredictos.DevuelveCoberturaPorEquivalencia = true;
    }

    private RequisitoTecDto PedirCurso(params string[] equivalentes)
    {
        ActivarEquivalencias();
        _tipos.ListaTiposDocumento.AddRange([_curso, _prl]);
        var requisito = Requisito(Pedido) with { TiposEquivalentesNombres = equivalentes };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        return requisito;
    }

    private RequisitoTecDto OtroNivel(RequisitoTecDto requisito, params string[] equivalentes)
    {
        var nivel = requisito with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "PorActividad", TiposEquivalentesNombres = equivalentes };
        _requisitos.Add(nivel);
        return nivel;
    }

    /// <summary>El veredicto con el documento clasificado en otro tipo del Tenant TCE, que cubre por equivalencia esos niveles.</summary>
    private void Adjudicar(Documento documento, EstadoVeredictoTec estado, params RequisitoTecDto[] cubre)
    {
        _veredictos.Filas.Add(new VeredictoTecDto(_contrato, documento.Id, Guid.NewGuid(), estado, null, null,
            estado == EstadoVeredictoTec.Aceptada ? Validada : Rechazada, documento.FechaEmision, documento.FechaVencimiento, false));
        _veredictos.Coberturas[(_contrato, documento.Id)] = cubre.Select(n => n.RequisitoId).ToList();
    }

    private static void DebeFaltar(RequerimientoTecDto fila)
    {
        fila.TipoQueCubreNombre.Should().BeNull();
        fila.SubidaDelTipoPedido.Should().BeNull();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.EstadoDocumento.Should().BeNull();
        fila.DocumentosVigentes.Should().Be(0);
        fila.Veredicto.Should().BeNull();
    }

    [Fact]
    public async Task Sin_configuracion_se_pide_el_original_aunque_el_lector_devuelva_cobertura()
    {
        var nivel = PedirCurso(Equivalente);
        _equivalencias = null;
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Aceptada, nivel);

        var fila = (await Leer()).Single();
        DebeFaltar(fila);
        fila.TiposEquivalentesNombres.Should().NotBeNull().And.BeEmpty();
    }

    [Theory]
    [InlineData(false, true, EstadoVeredictoTec.Aceptada)]
    [InlineData(false, true, EstadoVeredictoTec.Rechazada)]
    [InlineData(true, false, EstadoVeredictoTec.Aceptada)]
    [InlineData(true, false, EstadoVeredictoTec.Rechazada)]
    [InlineData(false, false, EstadoVeredictoTec.Aceptada)]
    public async Task Sin_interruptor_o_sin_cobertura_solo_cuenta_el_tipo_pedido_antes_y_despues_del_veredicto(
        bool habilitadas, bool conCobertura, EstadoVeredictoTec estado)
    {
        var nivel = PedirCurso(Equivalente);
        _equivalencias = new(habilitadas);
        _veredictos.DevuelveCoberturaPorEquivalencia = conCobertura;
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var pendiente = (await Leer()).Single();
        DebeFaltar(pendiente);
        pendiente.TipoDocumentoNombre.Should().Be(Pedido);
        pendiente.TiposEquivalentesNombres.Should().NotBeNull().And.BeEmpty("no se anuncia lo que no se cuenta");
        pendiente.ParaSubir(Equivalente).Should().BeNull();
        pendiente.AdmiteSubida.Should().BeTrue();

        if (conCobertura)
            Adjudicar(documento, estado, nivel);
        else
            Veredicto(nivel, documento, estado, estado == EstadoVeredictoTec.Aceptada ? Validada : Rechazada, tipo: Guid.NewGuid());
        DebeFaltar((await Leer()).Single());

        var original = DocumentoDe(_asignado, _curso, VigenciaDocumento.NoCaduca);
        Veredicto(nivel, original, EstadoVeredictoTec.Aceptada, Validada);
        (await Leer()).Single().Veredicto!.DocumentoOrigenId.Should().Be(original.Id);
    }

    [Fact]
    public async Task Apagado_un_tipo_pedido_en_otra_fila_solo_cuenta_en_la_suya()
    {
        PedirCurso(Equivalente);
        _equivalencias = new(false);
        _requisitos.Add(Requisito(Equivalente));
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var filas = await Leer();
        DebeFaltar(filas.Single(f => f.TipoDocumentoNombre == Pedido));
        filas.Single(f => f.TipoDocumentoNombre == Equivalente).PendienteDeValidacion!.DocumentoId.Should().Be(documento.Id);
    }

    [Fact]
    public async Task Con_el_interruptor_apagado_el_tipo_pedido_clasificado_como_equivalente_sigue_pendiente_de_validar()
    {
        var nivel = PedirCurso(Equivalente);
        _equivalencias = new();
        var documento = DocumentoDe(_asignado, _curso, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Aceptada, nivel);

        var fila = (await Leer()).Single();
        fila.Veredicto.Should().BeNull();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.PendienteDeValidacion!.DocumentoId.Should().Be(documento.Id);
    }

    [Fact]
    public async Task Al_retirar_la_equivalencia_se_pierden_el_veredicto_la_aportacion_y_la_cobertura_del_plan()
    {
        var nivel = PedirCurso(Equivalente);
        Asignar(trabajadores: [_noAsignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Aceptada, nivel);
        var filas = await Leer();
        var cubierta = filas.Single(f => f.SujetoId == _asignado.Id);
        DebeFaltar(filas.Single(f => f.SujetoId == _noAsignado.Id));
        cubierta.ParaSubir(Equivalente)!.OriginalParaCotejo!.DocumentoId.Should().Be(documento.Id);
        Tarea(cubierta).Should().Be(TareaDocumentalTec.Validado);

        _requisitos[0] = nivel with { TiposEquivalentesNombres = [] };
        var pendiente = (await Leer()).Single(f => f.SujetoId == _asignado.Id);
        pendiente.Id.Should().Be(cubierta.Id);
        DebeFaltar(pendiente);
        pendiente.ParaSubir(Equivalente).Should().BeNull();
        Tarea(pendiente).Should().Be(TareaDocumentalTec.Subir);

        TareaDocumentalTec Tarea(RequerimientoTecDto fila) =>
            ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [fila], Panorama(), [])!
                .Sujetos.Single().Requerimientos.Single().Tarea;
    }

    [Fact]
    public async Task El_equivalente_de_Empresa_solo_cubre_el_original_de_la_Empresa_propia()
    {
        ActivarEquivalencias();
        var nivel = Requisito("Certificado de la aseguradora", entidad: "Empresa")
            with
        { TiposEquivalentesNombres = [_seguro.Nombre] };
        _requisitos.Add(nivel);
        var ajeno = Documento.DeEmpresa(Guid.NewGuid(), _seguro.Id, _hoy, VigenciaDocumento.NoCaduca, "otra.pdf");
        _documentos.ListaDocumentos.Add(ajeno);
        Adjudicar(ajeno, EstadoVeredictoTec.Aceptada, nivel);
        DebeFaltar((await Leer()).Single());

        var propio = Documento.DeEmpresa(_propia.Id, _seguro.Id, _hoy, VigenciaDocumento.NoCaduca, "propia.pdf");
        _documentos.ListaDocumentos.Add(propio);
        Adjudicar(propio, EstadoVeredictoTec.Aceptada, nivel);
        var fila = (await Leer()).Single();
        fila.SujetoId.Should().Be(_propia.Id);
        fila.TipoQueCubreNombre.Should().Be(_seguro.Nombre);
        fila.Veredicto!.DocumentoOrigenId.Should().Be(propio.Id);
        fila.DocumentosVigentes.Should().Be(1);
        _requisitos[0] = nivel with { TiposEquivalentesNombres = [] };
        DebeFaltar((await Leer()).Single());
    }

    [Fact]
    public async Task Un_equivalente_sin_archivo_o_emitido_para_otro_contrato_no_cubre()
    {
        PedirCurso(Equivalente);
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca));
        DebeFaltar((await Leer()).Single());
        var paraOtro = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        DebeFaltar((await Leer(HandlerParaOtro((_contrato, paraOtro)))).Single());
        (await Leer()).Single().TipoQueCubreNombre.Should().Be(Equivalente);
    }

    [Fact]
    public async Task Un_equivalente_sin_decidir_queda_pendiente_de_validar_con_su_nombre_y_el_tipo_pedido_se_sube_aparte()
    {
        PedirCurso(Equivalente);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.TipoDocumentoNombre.Should().Be(Pedido);
        fila.TipoQueCubreNombre.Should().Be(Equivalente);
        fila.TiposEquivalentesNombres.Should().Equal(Equivalente);
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.DocumentosVigentes.Should().Be(1);
        fila.PendienteDeValidacion!.DocumentoId.Should().Be(documento.Id);
        fila.SubidaDelTipoPedido!.Id.Should().Be(fila.Id, "es la misma fila, no otro requerimiento");
        DebeFaltar(fila.SubidaDelTipoPedido);
        fila.SubidaDelTipoPedido.AdmiteSubida.Should().BeTrue();

        DebeFaltar((await Leer(conVeredictos: false)).Single());
    }

    [Fact]
    public async Task Un_equivalente_aceptado_valida_el_requerimiento_con_la_vigencia_que_pide_el_nivel()
    {
        var requisito = PedirCurso(Equivalente);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Aceptada, requisito);

        var fila = (await Leer()).Single();

        fila.TipoQueCubreNombre.Should().Be(Equivalente);
        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Aceptada, null, Validada, documento.Id));
        fila.DocumentoVencimiento.Should().Be(documento.FechaEmision.AddMonths(12));
    }

    [Theory]
    [InlineData(EstadoVeredictoTec.Aceptada)]
    [InlineData(EstadoVeredictoTec.Rechazada)]
    public async Task Un_documento_ya_clasificado_en_un_tipo_que_no_cubre_el_nivel_sale_como_falta(EstadoVeredictoTec estado)
    {
        // También es lo que pasa si la base no trae el dato: nunca se da por cubierto.
        PedirCurso(Equivalente);
        Adjudicar(DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca), estado);

        DebeFaltar((await Leer()).Single());
    }

    [Fact]
    public async Task La_equivalencia_de_un_contrato_no_vale_para_otro()
    {
        var requisito = PedirCurso(Equivalente);
        var sinDeclarar = requisito with { ContratoAccesoId = Guid.NewGuid(), RequisitoId = Guid.NewGuid(), TiposEquivalentesNombres = [] };
        var sinDecidir = requisito with { ContratoAccesoId = Guid.NewGuid(), RequisitoId = Guid.NewGuid() };
        _requisitos.AddRange([sinDeclarar, sinDecidir]);
        Asignar(sinDeclarar.ContratoAccesoId, trabajadores: [_asignado]);
        Asignar(sinDecidir.ContratoAccesoId, trabajadores: [_asignado]);
        Adjudicar(DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca), EstadoVeredictoTec.Aceptada, requisito, sinDeclarar, sinDecidir);

        var filas = (await Leer()).ToDictionary(f => f.ContratoAccesoId);

        filas[_contrato].Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
        DebeFaltar(filas[sinDeclarar.ContratoAccesoId]);
        filas[sinDecidir.ContratoAccesoId].TipoQueCubreNombre.Should().Be(Equivalente);
        filas[sinDecidir.ContratoAccesoId].Veredicto.Should().BeNull("el veredicto es del otro contrato");
    }

    [Fact]
    public async Task Un_equivalente_que_no_cubre_todos_los_niveles_exigidos_sale_como_falta_y_no_se_anuncia()
    {
        var requisito = PedirCurso(Equivalente);
        OtroNivel(requisito);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Single();
        DebeFaltar(fila);
        fila.TiposEquivalentesNombres.Should().BeEmpty("solo se nombran los que cubren todos los niveles");

        Adjudicar(documento, EstadoVeredictoTec.Aceptada, requisito);
        DebeFaltar((await Leer()).Single());
    }

    [Fact]
    public async Task Un_nivel_que_no_bloquea_no_impide_que_el_equivalente_cubra_lo_exigido()
    {
        var requisito = PedirCurso(Equivalente);
        _requisitos.Add(requisito with
        {
            RequisitoId = Guid.NewGuid(),
            CapaPlantilla = "PorActividad",
            BloqueaAcceso = false,
            TiposEquivalentesNombres = [],
        });
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        (await Leer()).Single().TipoQueCubreNombre.Should().Be(Equivalente);
    }

    [Fact]
    public async Task Dos_equivalentes_parciales_cubren_juntos_cuando_estan_aceptados_y_manda_el_que_vence_antes()
    {
        var requisito = PedirCurso(Equivalente);
        var otro = OtroNivel(requisito, _prl.Nombre);
        var altura = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        var prl = DocumentoDe(_asignado, _prl, VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));
        Adjudicar(altura, EstadoVeredictoTec.Aceptada, requisito);
        DebeFaltar((await Leer()).Single());

        Adjudicar(prl, EstadoVeredictoTec.Aceptada, otro);

        var fila = (await Leer()).Single();
        fila.TipoQueCubreNombre.Should().Be(_prl.Nombre);
        fila.Veredicto!.DocumentoOrigenId.Should().Be(prl.Id);
        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(3));
    }

    [Theory]
    [InlineData(EstadoRevisionNivelTec.Pendiente)]
    [InlineData(EstadoRevisionNivelTec.Rechazada)]
    public async Task La_revision_abierta_de_un_nivel_impide_dar_por_validado_el_equivalente(EstadoRevisionNivelTec estado)
    {
        var requisito = PedirCurso(Equivalente);
        var otro = OtroNivel(requisito, Equivalente);
        Adjudicar(DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca), EstadoVeredictoTec.Aceptada, requisito, otro);
        var revision = new RevisionNivelTecDto(otro.RequisitoId, estado, Rechazada, true);
        _veredictos.Filas[0] = _veredictos.Filas[0] with { Revisiones = [revision] };

        var fila = (await Leer()).Single();

        fila.TipoQueCubreNombre.Should().Be(Equivalente);
        fila.Veredicto?.Estado.Should().Be(EstadoVeredictoTec.Rechazada);
        (fila.Veredicto is null).Should().Be(estado == EstadoRevisionNivelTec.Pendiente);
        fila.Niveles.Single(n => n.RequisitoId == otro.RequisitoId).Revision.Should().Be(revision);
    }

    [Fact]
    public async Task La_tolerancia_no_se_aplica_a_un_equivalente()
    {
        // Con tolerancia, el equivalente vencido ayer seguiría cubriendo y taparía el documento pedido que espera validación.
        var requisito = PedirCurso(Equivalente) with { ToleranciaDias = 30 };
        _requisitos[0] = requisito;
        Adjudicar(DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1))), EstadoVeredictoTec.Aceptada, requisito);
        _veredictos.Filas[0] = _veredictos.Filas[0] with { TipoTceAdmiteTolerancia = true };

        var vencida = (await Leer()).Single();
        vencida.TipoQueCubreNombre.Should().Be(Equivalente);
        vencida.EstadoDocumento.Should().Be(EstadoDocumento.Vencido);

        var pedido = DocumentoDe(_asignado, _curso, VigenciaDocumento.NoCaduca);
        var fila = (await Leer()).Single();
        fila.TipoQueCubreNombre.Should().BeNull();
        fila.PendienteDeValidacion!.DocumentoId.Should().Be(pedido.Id);
    }

    [Fact]
    public async Task Un_equivalente_rechazado_dice_por_que_y_se_corrige_con_ese_original()
    {
        var requisito = PedirCurso(Equivalente);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Rechazada, requisito);
        _veredictos.Filas[0] = _veredictos.Filas[0] with { CausaRechazo = CausaRechazoEvidenciaInbound.Ilegible, MotivoRechazo = "Falta el sello." };

        var fila = (await Leer()).Single();

        fila.TipoQueCubreNombre.Should().Be(Equivalente);
        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, "Falta el sello.", Rechazada, documento.Id));
        fila.OriginalRechazado!.DocumentoId.Should().Be(documento.Id);
    }

    [Fact]
    public async Task Una_aptitud_equivalente_rechazada_sale_como_Rechazada_sin_causa_ni_motivo()
    {
        var requisito = PedirCurso(Equivalente);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Rechazada, requisito);

        var fila = (await Leer()).Single();

        fila.TipoQueCubreNombre.Should().Be(Equivalente);
        fila.Veredicto.Should().Be(new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, null, Rechazada, documento.Id));
        fila.OriginalRechazado!.DocumentoId.Should().Be(documento.Id, "tiene que poder corregirlo");
    }

    [Fact]
    public async Task Una_aptitud_equivalente_aceptada_no_se_distingue_de_la_que_espera_validacion()
    {
        // La función devuelve la misma fila con «Apto» y con «No apto»: reservada y sin niveles.
        PedirCurso(Equivalente);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        var antes = await Leer();
        antes.Single().TipoQueCubreNombre.Should().Be(Equivalente);
        antes.Single().Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);

        Adjudicar(documento, EstadoVeredictoTec.Aceptada);
        _veredictos.Reservadas.Add((_contrato, documento.Id));

        var despues = await Leer();
        despues.Should().BeEquivalentTo(antes);
        despues.Single().OriginalParaCotejo.Should().Be(antes.Single().OriginalParaCotejo);
    }

    [Fact]
    public async Task Con_el_tipo_pedido_rechazado_manda_el_equivalente_a_la_espera_y_cada_subida_recuerda_su_original()
    {
        var requisito = PedirCurso(Equivalente);
        var pedido = DocumentoDe(_asignado, _curso, VigenciaDocumento.NoCaduca);
        Veredicto(requisito, pedido, EstadoVeredictoTec.Rechazada, Rechazada, "Falta la firma.");
        (await Leer()).Single().TipoQueCubreNombre.Should().BeNull();
        var equivalente = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        var referencias = new ReferenciasCorreccionTec();

        var fila = (await Handler(referencias: referencias).Handle(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true), default)).Single();

        fila.TipoQueCubreNombre.Should().Be(Equivalente);
        fila.Veredicto.Should().BeNull();
        fila.SubidaDelTipoPedido!.Veredicto!.MotivoRechazo.Should().Be("Falta la firma.");
        referencias.Buscar(ReferenciasCorreccionTec.ClaveDe(fila.Id, Equivalente))!.Original!.DocumentoId.Should().Be(equivalente.Id);
        referencias.Buscar(fila.Id)!.Original!.DocumentoId.Should().Be(pedido.Id);
    }

    [Fact]
    public async Task Un_equivalente_aceptado_manda_sobre_el_tipo_pedido_que_espera_validacion()
    {
        var requisito = PedirCurso(Equivalente);
        var pedido = DocumentoDe(_asignado, _curso, VigenciaDocumento.NoCaduca);
        var equivalente = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        (await Leer()).Single().TipoQueCubreNombre.Should().BeNull("sin decidir ninguno, manda el tipo pedido");

        Adjudicar(equivalente, EstadoVeredictoTec.Aceptada, requisito);

        var fila = (await Leer()).Single();
        fila.TipoQueCubreNombre.Should().Be(Equivalente);
        fila.Veredicto!.DocumentoOrigenId.Should().Be(equivalente.Id);
        fila.DocumentosVigentes.Should().Be(1, "se cuentan los originales del tipo que se sube");
        fila.SubidaDelTipoPedido!.PendienteDeValidacion!.DocumentoId.Should().Be(pedido.Id);
    }

    [Fact]
    public async Task Un_original_del_tipo_pedido_aceptado_en_un_tipo_equivalente_valida_el_requerimiento()
    {
        var requisito = PedirCurso(Equivalente);
        var documento = DocumentoDe(_asignado, _curso, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Aceptada, requisito);

        var fila = (await Leer()).Single();

        fila.TipoQueCubreNombre.Should().BeNull("el documento propio es del tipo pedido");
        fila.Veredicto!.DocumentoOrigenId.Should().Be(documento.Id);
    }

    [Fact]
    public async Task El_reingreso_descarta_tambien_un_equivalente_anterior()
    {
        var requisito = PedirCurso(Equivalente);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Adjudicar(documento, EstadoVeredictoTec.Aceptada, requisito);
        _requisitos[0] = requisito with
        {
            TratamientoReingreso = TratamientoRequisitosReingreso.Rechazar,
            ReingresoEnUtc = documento.CreadoEnUtc.AddMinutes(1),
        };

        var fila = (await Leer()).Single();

        fila.TipoQueCubreNombre.Should().BeNull();
        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso);
    }

    [Fact]
    public async Task El_equivalente_aplica_la_misma_correspondencia_de_nombres_que_el_pedido()
    {
        PedirCurso("formación en altura");
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        (await Leer()).Single().TipoQueCubreNombre.Should().Be("formación en altura");
    }

    [Fact]
    public async Task El_plan_nombra_el_tipo_que_cubre_el_requerimiento()
    {
        PedirCurso(Equivalente);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        var fila = (await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default)).Single();

        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [fila], Panorama(), [])!
            .Sujetos.Single().Requerimientos.Single();

        tarea.TipoDocumento.Should().Be(Pedido);
        tarea.TipoQueCubre.Should().Be(Equivalente);
    }
}
