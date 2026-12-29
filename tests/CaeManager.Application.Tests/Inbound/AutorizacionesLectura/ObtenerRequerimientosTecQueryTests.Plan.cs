using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

public partial class ObtenerRequerimientosTecQueryTests
{
    private QuienLeeDto Panorama(EstadoLecturaTenantTce estado = EstadoLecturaTenantTce.Lee, bool enVigor = true) =>
        new(new ConsentimientoVigenteDto(Guid.NewGuid(), Validada, "1", null),
            [new TenantTceQuienLeeDto(_tenantTce, null, null, EstadoConfirmacionPar.Confirmado, 1, null,
                [new ContratoQuienLeeDto(_contrato, _centro, null, "Activo", _hoy, null, enVigor)], estado)], true);

    private async Task<RequerimientoTecDto> PrepararFila(bool confirmada)
    {
        Asignar(trabajadores: [_asignado]);
        if (confirmada)
            _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        _requisitos.Add(Requisito(_formacion.Nombre));
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(1)));
        return (await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default)).Single();
    }

    [Fact]
    public async Task El_plan_ofrece_solo_idiomas_del_nivel_efectivo_para_esa_persona_y_contrato()
    {
        var fila = await PrepararFila(true);
        var nivel = new NivelRequerimientoTecDto(Guid.NewGuid(), "DeCentro", "EspecificoCentro");
        var es = new OpcionFormularioCentroTec(Guid.NewGuid(), nivel.RequisitoId, "es", true);
        var ca = es with { PublicacionId = Guid.NewGuid(), Idioma = "ca", Colectivo = false };
        var disponible = new FormularioDisponibleTec(_contrato, fila.TipoDocumentoId, "Trabajador", es);
        FormularioDisponibleTec[] opciones =
        [
            disponible, disponible, disponible with { Opcion = ca },
            disponible with { ContratoAccesoId = Guid.NewGuid(), Opcion = es with { Idioma = "fr" } },
            disponible with { TipoDocumentoId = Guid.NewGuid(), Opcion = es with { Idioma = "de" } },
            disponible with { Entidad = "Empresa", Opcion = ca with { Idioma = "it" } },
            disponible with { Opcion = ca with { RequisitoId = Guid.NewGuid() } }
        ];
        IReadOnlyList<OpcionFormularioCentroTec> Para(RequerimientoTecDto sujeto) =>
            ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [sujeto], Panorama(), opciones)!
                .Sujetos.Single().Requerimientos.Single().Formularios;

        var aplicable = fila with { Niveles = [nivel] };
        Para(aplicable).Should().Equal(ca, es);
        Para(aplicable with { AsignacionConfirmada = false }).Should().BeEmpty();
        Para(fila).Should().BeEmpty();
        Para(aplicable with { EsAptitudMedica = true }).Should().BeEmpty();
        Para(aplicable with { Niveles = [nivel with { AmbitoDocumento = "GeneralTec" }] }).Should().BeEmpty();
        Para(aplicable with { Niveles = [nivel with { CapaPlantilla = "ExigenciaContrato" }] }).Should().BeEmpty();
    }

    /// <summary>La generación exige que la persona esté de alta en la Empresa propia: el plan no ofrece lo que se rechazaría.</summary>
    [Theory]
    [InlineData(null, null, true)]
    [InlineData(0, null, true)]
    [InlineData(1, null, false)]
    [InlineData(-30, 0, true)]
    [InlineData(-30, -1, false)]
    public async Task El_plan_solo_ofrece_formularios_de_quien_esta_de_alta_ese_dia(int? alta, int? baja, bool seOfrece)
    {
        _asignado.ActualizarFicha(null, null, null, null, null, alta is { } a ? _hoy.AddDays(a) : null, baja is { } b ? _hoy.AddDays(b) : null,
            null, null, null, null);

        await ComprobarFormularioAsync(seOfrece);
    }

    [Fact]
    public async Task El_plan_no_ofrece_formularios_de_un_Trabajador_de_otra_Empresa_empleadora()
    {
        _empresas.ListaEmpresas.Remove(_propia);
        var otraPropia = new Empresa("Otra propia S.L.");
        _empresas.ListaEmpresas.Add(otraPropia);

        await ComprobarFormularioAsync(seOfrece: false);
    }

    private async Task ComprobarFormularioAsync(bool seOfrece)
    {
        var fila = await PrepararFila(true);
        var nivel = new NivelRequerimientoTecDto(Guid.NewGuid(), "DeCentro", "EspecificoCentro");
        var opcion = new OpcionFormularioCentroTec(Guid.NewGuid(), nivel.RequisitoId, "es", true);

        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [fila with { Niveles = [nivel] }], Panorama(),
            [new FormularioDisponibleTec(_contrato, fila.TipoDocumentoId, "Trabajador", opcion)])!.Sujetos.Single().Requerimientos.Single();

        tarea.Formularios.Should().HaveCount(seOfrece ? 1 : 0, "la tarea sigue a la vista en los dos casos");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_plan_distingue_un_contrato_sin_documentos_de_Trabajador_de_uno_sin_asignaciones(bool pide)
    {
        var contrato = new ContratoVinculadoTecDto(_contrato, _tenantTce, "Delta Sur", _centro, "Nave", "Activo",
            _hoy.AddDays(-1), null, null);
        _requisitos.Add(Requisito(_formacion.Nombre, contrato: Guid.NewGuid()));
        if (pide)
            _requisitos.Add(Requisito(_formacion.Nombre));

        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        filas.Should().BeEmpty();
        var plan = ObtenerPlanDocumentalTecQueryHandler.ConAsignaciones(contrato, true, [], filas, Panorama(), []);
        plan!.SinDocumentosDeTrabajador.Should().Be(!pide);
        ObtenerPlanDocumentalTecQueryHandler.ConAsignaciones(contrato, true, [], [], Panorama(), [])!
            .SinDocumentosDeTrabajador.Should().BeFalse("una lectura sin información del contrato no acredita la ausencia");
    }

    [Fact]
    public async Task El_plan_identifica_al_asignado_sin_requisitos_y_descarta_asignaciones_ambiguas_o_sustituidas()
    {
        var contrato = new ContratoVinculadoTecDto(_contrato, _tenantTce, "Delta Sur", _centro, "Nave", "Activo",
            _hoy.AddDays(-1), null, null);
        var fila = await PrepararFila(confirmada: true);
        var asignada = new ObtenerPlanDocumentalTecQueryHandler.AsignacionPlanTec(
            fila.AsignacionId!.Value, fila.SujetoId, "Ana", "Vidal", true);
        var nueva = new ObtenerPlanDocumentalTecQueryHandler.AsignacionPlanTec(
            Guid.NewGuid(), Guid.NewGuid(), "Inés", "Vidal", false);
        PlanDocumentalTecDto? Plan(IReadOnlyList<ObtenerPlanDocumentalTecQueryHandler.AsignacionPlanTec> asignaciones) =>
            ObtenerPlanDocumentalTecQueryHandler.ConAsignaciones(contrato, true, asignaciones, [fila], Panorama(), []);

        ObtenerPlanDocumentalTecQueryHandler.ParticipacionEnVigor(contrato, Panorama()).Should().BeTrue();
        ObtenerPlanDocumentalTecQueryHandler.ParticipacionEnVigor(contrato, Panorama(enVigor: false)).Should().BeFalse();
        ObtenerPlanDocumentalTecQueryHandler.ParticipacionEnVigor(contrato with { CentroId = Guid.NewGuid() }, Panorama()).Should().BeNull();
        ObtenerPlanDocumentalTecQueryHandler.ParticipacionEnVigor(contrato with { TenantTceId = Guid.NewGuid() }, Panorama()).Should().BeNull();
        var plan = Plan([asignada, nueva])!;
        plan.SinRequerimientosVisibles.Should().BeFalse();
        plan.Contrato!.CentroId.Should().Be(_centro);
        var pendiente = plan.Sujetos.Single(s => s.SujetoId == nueva.TrabajadorId);
        pendiente.FaltaConfirmarAsignacion.Should().BeTrue();
        pendiente.Requerimientos.Should().BeEmpty();
        Plan([asignada, asignada]).Should().BeNull();
        Plan([asignada with { Id = Guid.NewGuid() }]).Should().BeNull();
        Plan([asignada with { Confirmada = false }]).Should().BeNull();
        Plan([nueva]).Should().BeNull();

        var sinConsentimiento = new QuienLeeDto(null, [], false);
        var vacio = ObtenerPlanDocumentalTecQueryHandler.ConAsignaciones(contrato, true, [nueva], [], sinConsentimiento, [])!;
        vacio.SinRequerimientosVisibles.Should().BeTrue();
        vacio.Lectura.Should().Be(SituacionLecturaTec.SinConsentimiento);
        vacio.Sujetos.Single().FaltaConfirmarAsignacion.Should().BeTrue();
    }

    [Fact]
    public async Task Plan_acota_el_contrato_agrupa_las_capas_y_separa_la_asignacion_de_la_entrega()
    {
        var otro = Guid.NewGuid();
        Asignar(contrato: otro, trabajadores: [_asignado]);
        _requisitos.Add(Requisito(_formacion.Nombre, contrato: otro));
        _requisitos.Add(Requisito(_seguro.Nombre, "Empresa"));
        Asignar(trabajadores: [_asignado]);
        var nivel = Requisito(_formacion.Nombre);
        _requisitos.Add(nivel);
        _requisitos.Add(nivel with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "DeContrato" });
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(1)));
        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        filas.Should().HaveCount(2).And.OnlyContain(f => f.ContratoAccesoId == _contrato);
        var plan = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!;
        plan.Sujetos.Should().HaveCount(2);
        plan.Sujetos[0].Requerimientos.Single().Tarea.Should().Be(TareaDocumentalTec.Subir);
        plan.Sujetos[1].FaltaConfirmarAsignacion.Should().BeTrue();
        plan.Sujetos[1].Requerimientos.Single().Tarea.Should().Be(TareaDocumentalTec.GuardadoSinEntrega);
        ObtenerPlanDocumentalTecQueryHandler.Componer(otro, filas, Panorama()).Should().BeNull();
    }

    [Theory]
    [InlineData(EstadoLecturaTenantTce.Lee, true, TareaDocumentalTec.PendienteDeValidar)]
    [InlineData(EstadoLecturaTenantTce.Lee, false, TareaDocumentalTec.GuardadoSinEntrega)]
    [InlineData(EstadoLecturaTenantTce.RevocadaPorTi, true, TareaDocumentalTec.GuardadoSinEntrega)]
    [InlineData(EstadoLecturaTenantTce.SinConfirmar, true, TareaDocumentalTec.GuardadoSinEntrega)]
    [InlineData(EstadoLecturaTenantTce.Rechazado, true, TareaDocumentalTec.GuardadoSinEntrega)]
    public async Task Plan_no_equipara_guardar_con_entregar(EstadoLecturaTenantTce estado, bool vigente, TareaDocumentalTec esperado)
    {
        var fila = await PrepararFila(true);
        var panorama = Panorama(estado, vigente);
        var plan = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [fila], panorama)!;
        plan.Sujetos.Single().FaltaConfirmarAsignacion.Should().BeFalse();
        var tarea = plan.Sujetos.Single().Requerimientos.Single();
        tarea.Tarea.Should().Be(esperado);
        tarea.OriginalParaCorreccion.Should().NotBeNull().And.Be(fila.PendienteDeValidacion);
        var sinConsentimiento = panorama with { Consentimiento = null };
        ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [fila], sinConsentimiento)!
            .Sujetos.Single().Requerimientos.Single().Tarea.Should().Be(TareaDocumentalTec.GuardadoSinEntrega);
    }

    [Fact]
    public async Task Una_renovacion_pendiente_conserva_la_aceptacion_vencida_y_permite_corregir_solo_el_nuevo_original()
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        anterior.CorregirVigencia(_hoy.AddMonths(-3), anterior.Vigencia);
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);
        var nuevo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));

        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        var plan = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!;
        var tarea = plan.Sujetos.Single().Requerimientos.Single();
        tarea.Tarea.Should().Be(TareaDocumentalTec.Renovar);
        filas.Single().Veredicto!.DocumentoOrigenId.Should().Be(anterior.Id);
        filas.Single().DocumentoVencimiento.Should().Be(anterior.FechaVencimiento);
        tarea.TipoDocumentoId.Should().Be(requisito.TipoDocumentoId);
        tarea.BloqueaAcceso.Should().Be(filas.Single().BloqueaAcceso);
        var informativo = filas.Single() with { BloqueaAcceso = false };
        ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [informativo], Panorama())!
            .Sujetos.Single().Requerimientos.Single().BloqueaAcceso.Should().BeFalse();
        tarea.OriginalParaCorreccion!.DocumentoId.Should().Be(nuevo.Id);
        tarea.OriginalParaCorreccion.Version.Should().Be(nuevo.Version);
        (await Leer()).Single().OriginalParaCotejo.Should().Be(tarea.OriginalParaCorreccion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plan_solo_permite_renovar_el_original_unico_cuando_vence_el_plazo_del_contrato(bool varios)
    {
        var requisito = Requisito(_formacion.Nombre) with { VigenciaMeses = 1 };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var original = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, original, EstadoVeredictoTec.Aceptada, Validada);
        if (varios)
            DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var filas = await Leer();
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!
            .Sujetos.Single().Requerimientos.Single();

        filas.Single().DocumentosVigentes.Should().Be(varios ? 2 : 1);
        tarea.Tarea.Should().Be(TareaDocumentalTec.Renovar);
        tarea.AdmiteSubida.Should().Be(!varios);
        tarea.MotivoBloqueoSubida.Should().Be(varios ? MotivoBloqueoSubidaTec.VariosOriginalesVigentes : null);
        filas.Single().AdmiteSubida.Should().Be(!varios);
        if (varios)
            tarea.OriginalParaCorreccion.Should().BeNull();
        else
        {
            var visto = tarea.OriginalParaCorreccion!;
            visto.DocumentoId.Should().Be(original.Id);
            visto.Version.Should().Be(original.Version);
            visto.EsRenovacion.Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(false, 0, EstadoRevisionNivelTec.Incompleta, TareaDocumentalTec.Completar)]
    [InlineData(false, 1, EstadoRevisionNivelTec.Incompleta, TareaDocumentalTec.Completar)]
    [InlineData(false, 1, EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    [InlineData(true, 2, EstadoRevisionNivelTec.Incompleta, TareaDocumentalTec.Completar)]
    [InlineData(true, 2, EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    [InlineData(true, 0, EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    [InlineData(true, 1, EstadoRevisionNivelTec.Incompleta, TareaDocumentalTec.Completar)]
    [InlineData(true, 1, EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    public async Task Plan_mantiene_la_subsanacion_de_pago_con_el_nivel_de_acceso_aceptado(
        bool caducadoEnTec, int adicionales, EstadoRevisionNivelTec estado, TareaDocumentalTec esperada)
    {
        var acceso = Requisito(_formacion.Nombre);
        var pago = acceso with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "DeContrato", BloqueaAcceso = false };
        _requisitos.Add(acceso);
        _requisitos.Add(pago);
        Asignar(trabajadores: [_asignado]);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        var original = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(acceso, original, EstadoVeredictoTec.Aceptada, Validada);
        if (caducadoEnTec)
            original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        var vigente = original;
        for (var i = 0; i < adicionales; i++)
            vigente = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        var revision = new RevisionNivelTecDto(pago.RequisitoId, estado, Rechazada, false);
        _veredictos.Filas[0] = _veredictos.Filas[0] with { Revisiones = [revision] };
        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!
            .Sujetos.Single().Requerimientos.Single();
        tarea.Tarea.Should().Be(esperada);
        var vigentes = adicionales + (caducadoEnTec ? 0 : 1);
        filas.Single().DocumentosVigentes.Should().Be(vigentes);
        filas.Single().SubsanacionPago.Should().Be(revision);
        tarea.AdmiteSubida.Should().Be(vigentes <= 1);
        tarea.MotivoBloqueoSubida.Should().Be(vigentes > 1 ? MotivoBloqueoSubidaTec.VariosOriginalesVigentes : null);
        if (vigentes == 0)
        {
            // El plan ofrece un alta: el comando no debe exigir después la sustitución del original vencido.
            filas.Single().OriginalDeLaAccion.Should().BeNull();
            filas.Single().OriginalParaCotejo.Should().BeNull();
        }
        if (vigentes != 1)
            tarea.OriginalParaCorreccion.Should().BeNull();
        else
        {
            tarea.OriginalParaCorreccion!.DocumentoId.Should().Be(vigente.Id);
            tarea.OriginalParaCorreccion.Version.Should().Be(vigente.Version);
            if (!caducadoEnTec)
                tarea.OriginalParaCorreccion.Rechazo!.Revision.Should().Be(revision);
        }
        filas.Single().Niveles.Single(n => n.RequisitoId == pago.RequisitoId).Revision.Should().Be(revision);
        filas.Single().Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
        filas.Single().Veredicto!.DocumentoOrigenId.Should().Be(original.Id);
    }

    [Fact]
    public async Task Plan_no_subsana_el_pago_sobre_otro_documento_aceptado()
    {
        var acceso = Requisito(_formacion.Nombre) with { VigenciaMeses = 12 };
        var pago = acceso with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "DeContrato", BloqueaAcceso = false, VigenciaMeses = 1 };
        _requisitos.Add(acceso);
        _requisitos.Add(pago);
        Asignar(trabajadores: [_asignado]);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        var revisado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        revisado.CorregirVigencia(_hoy.AddDays(-5), VigenciaDocumento.NoCaduca);
        Veredicto(acceso, revisado, EstadoVeredictoTec.Aceptada, Validada);
        _veredictos.Filas[0] = _veredictos.Filas[0] with { Revisiones = [new RevisionNivelTecDto(pago.RequisitoId, EstadoRevisionNivelTec.Rechazada, Rechazada, false)] };
        revisado.CorregirVigencia(revisado.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        var otro = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        otro.CorregirVigencia(_hoy.AddMonths(-2), VigenciaDocumento.NoCaduca);
        Veredicto(acceso, otro, EstadoVeredictoTec.Aceptada, Validada);

        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);

        filas.Single().Veredicto!.DocumentoOrigenId.Should().Be(revisado.Id, "control: la fila enseña el revisado");
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!
            .Sujetos.Single().Requerimientos.Single();
        tarea.Tarea.Should().Be(TareaDocumentalTec.Corregir);
        tarea.AdmiteSubida.Should().BeFalse();
        tarea.MotivoBloqueoSubida.Should().Be(MotivoBloqueoSubidaTec.OtroOriginalVigente);
        tarea.OriginalParaCorreccion.Should().BeNull();
    }

    [Theory]
    [InlineData(EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    [InlineData(EstadoRevisionNivelTec.Incompleta, TareaDocumentalTec.Completar)]
    public async Task Plan_subsana_el_original_vigente_con_revision_por_nivel_aunque_haya_una_aceptacion_vencida(
        EstadoRevisionNivelTec estado, TareaDocumentalTec esperada)
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        var anterior = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        anterior.CorregirVigencia(_hoy.AddMonths(-3), anterior.Vigencia);
        Veredicto(requisito, anterior, EstadoVeredictoTec.Aceptada, Validada);
        var nuevo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        Veredicto(requisito, nuevo, EstadoVeredictoTec.Aceptada, Validada);
        var revision = new RevisionNivelTecDto(requisito.RequisitoId, estado, Rechazada, false);
        _veredictos.Filas[1] = _veredictos.Filas[1] with { Revisiones = [revision] };

        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!
            .Sujetos.Single().Requerimientos.Single();

        tarea.Tarea.Should().Be(esperada);
        tarea.OriginalParaCorreccion.Should().Be(new OriginalParaCorreccionTec(nuevo.Id, nuevo.Version)
        {
            Decision = DecisionObservadaTec.De(_veredictos.Filas[1], [requisito.RequisitoId]),
            Rechazo = new(_contrato, requisito.TipoDocumentoId, Rechazada, estado == EstadoRevisionNivelTec.Incompleta, revision)
        });
        filas.Single().RequiereRenovacion.Should().BeFalse();
    }

    [Theory]
    [InlineData(EstadoRevisionNivelTec.Rechazada)]
    [InlineData(EstadoRevisionNivelTec.Incompleta)]
    [InlineData(EstadoRevisionNivelTec.Pendiente)]
    public async Task Plan_renueva_si_la_revision_esta_en_tolerancia_pero_no_quedan_originales_vigentes(EstadoRevisionNivelTec estado)
    {
        var requisito = Requisito(_formacion.Nombre) with { ToleranciaDias = 7 };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        foreach (var dias in new[] { -30, -1 })
        {
            var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(dias)));
            documento.CorregirVigencia(_hoy.AddMonths(-3), documento.Vigencia);
            Veredicto(requisito, documento, EstadoVeredictoTec.Aceptada, Validada, tipoTceAdmiteTolerancia: true);
        }
        _veredictos.Filas[1] = _veredictos.Filas[1] with { Revisiones = [new(requisito.RequisitoId, estado, Rechazada, false)] };

        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!
            .Sujetos.Single().Requerimientos.Single();
        filas.Single().DocumentosVigentes.Should().Be(0);
        tarea.Tarea.Should().Be(TareaDocumentalTec.Renovar);
        // Decisión del 2026-12-18: renovar es sustituir el original aceptado, también vencido.
        tarea.OriginalParaCorreccion.Should().NotBeNull();
        tarea.OriginalParaCorreccion!.EsRenovacion.Should().BeTrue();
        // El que vence ayer, dentro de la tolerancia: no el vencido hace treinta días.
        tarea.OriginalParaCorreccion.DocumentoId.Should().Be(_documentos.ListaDocumentos[1].Id);
        tarea.AdmiteSubida.Should().BeTrue();
    }

    [Fact]
    public async Task Plan_distingue_renovacion_correccion_y_documento_incompleto_sin_copiar_el_motivo()
    {
        var fila = await PrepararFila(true);
        TareaRequerimientoTecDto Tarea(RequerimientoTecDto f) =>
            ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, [f], Panorama())!.Sujetos.Single().Requerimientos.Single();
        var rechazo = new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, "detalle reservado", Rechazada, Guid.NewGuid());
        Tarea(fila with { Veredicto = rechazo }).Tarea.Should().Be(TareaDocumentalTec.Corregir);
        Tarea(fila with { Veredicto = rechazo }).MotivoRechazo.Should().BeNull();
        Tarea(fila with { Veredicto = rechazo with { EsIncompleto = true } }).Tarea.Should().Be(TareaDocumentalTec.Completar);
        var aceptada = fila with { Veredicto = new(EstadoVeredictoTec.Aceptada, null, Validada, Guid.NewGuid()) };
        Tarea(aceptada).Tarea.Should().Be(TareaDocumentalTec.Validado);
        var incompleta = Tarea(aceptada with { RechazoSustituta = rechazo with { EsIncompleto = true } });
        incompleta.Tarea.Should().Be(TareaDocumentalTec.Completar);
        incompleta.MotivoRechazo.Should().Be(rechazo.MotivoRechazo);
        Tarea(aceptada).AdmiteSubida.Should().BeTrue();
        Tarea(aceptada with { EstadoDocumento = EstadoDocumento.Vencido }).Tarea.Should().Be(TareaDocumentalTec.Renovar);
        Tarea(fila with { DocumentosVigentes = 2 }).OriginalParaCorreccion.Should().BeNull();
    }
}
