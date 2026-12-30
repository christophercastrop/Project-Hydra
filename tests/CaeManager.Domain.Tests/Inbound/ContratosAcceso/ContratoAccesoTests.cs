using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

public class ContratoAccesoTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);
    private static readonly DateOnly Fin = new(2026, 3, 31);
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly DateTime Ahora = new(2026, 2, 20, 10, 0, 0, DateTimeKind.Utc);

    private static ContratoAcceso Contrato(DateOnly? fin = null, string? notas = null, bool pendiente = false) =>
        ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, fin, notas, pendienteDeConfirmar: pendiente);

    [Theory]
    [InlineData(PropiaActividadContrato.Si)]
    [InlineData(PropiaActividadContrato.No)]
    public void No_lo_se_deja_el_alta_pendiente_hasta_resolver_y_confirmar(PropiaActividadContrato respuesta)
    {
        var duda = new CondicionesContratoAcceso(null, PropiaActividadContrato.NoLoSe, null, null, null, null);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, Fin, null, duda);
        contrato.Estado.Should().Be(EstadoContratoAcceso.PendienteDeConfirmar);
        contrato.VigenteEn(Inicio).Should().BeFalse();
        FluentActions.Invoking(contrato.ConfirmarPorTenantContratista).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => contrato.FijarCondiciones(CondicionesContratoAcceso.SinFijar))
            .Should().Throw<InvalidOperationException>();
        contrato.PropiaActividad.Should().Be(PropiaActividadContrato.NoLoSe);
        contrato.FijarCondiciones(new CondicionesContratoAcceso(null, respuesta, null, null, null, null)).Should().BeTrue();
        contrato.Estado.Should().Be(EstadoContratoAcceso.PendienteDeConfirmar);
        contrato.ConfirmarPorTenantContratista();
        contrato.VigenteEn(Inicio).Should().BeTrue();
        FluentActions.Invoking(() => contrato.FijarCondiciones(duda)).Should().Throw<InvalidOperationException>();
        contrato.PropiaActividad.Should().Be(respuesta);
    }

    [Fact]
    public void No_lo_se_permite_rechazar_sin_activar()
    {
        var contrato = Contrato(pendiente: true);
        contrato.FijarCondiciones(new CondicionesContratoAcceso(null, PropiaActividadContrato.NoLoSe, null, null, null, null));
        contrato.RechazarPorTenantContratista();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Rechazado);
    }

    /// <summary>Un contrato con fin contratado en el estado pedido, llegando a él por las transiciones válidas.</summary>
    private static ContratoAcceso EnEstado(EstadoContratoAcceso estado)
    {
        var pendiente = estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Rechazado;
        var contrato = Contrato(Fin, pendiente: pendiente);
        switch (estado)
        {
            case EstadoContratoAcceso.Rechazado: contrato.RechazarPorTenantContratista(); break;
            case EstadoContratoAcceso.Suspendido: contrato.Suspender(); break;
            case EstadoContratoAcceso.Finalizado: contrato.Finalizar(Inicio.AddDays(5)); break;
            case EstadoContratoAcceso.Cancelado: contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: false); break;
        }
        contrato.Estado.Should().Be(estado);
        return contrato;
    }

    public static TheoryData<EstadoContratoAcceso> TodosLosEstados()
    {
        var datos = new TheoryData<EstadoContratoAcceso>();
        foreach (var estado in Enum.GetValues<EstadoContratoAcceso>())
            datos.Add(estado);
        return datos;
    }

    /// <summary>Decisión del 2026-12-08: el primer día que se elige para un ajuste no es anterior al inicio del contrato.</summary>
    [Fact]
    public void ExigirAjustableDesde_acepta_el_inicio_del_contrato_y_rechaza_el_dia_anterior()
    {
        var contrato = Contrato(Fin);

        FluentActions.Invoking(() => contrato.ExigirAjustableDesde(Inicio, null)).Should().NotThrow();
        FluentActions.Invoking(() => contrato.ExigirAjustableDesde(Inicio.AddDays(10), Fin)).Should().NotThrow();
        FluentActions.Invoking(() => contrato.ExigirAjustableDesde(Inicio.AddDays(-1), null))
            .Should().Throw<ArgumentException>().Which.Message.Should().StartWith("Un ajuste no empieza antes que su contrato de acceso.");
    }

    /// <summary>
    /// <see cref="ContratoAcceso.ExigirAjustable"/> no mira el inicio: la usan el sustituto desde mañana de un ajuste en vigor,
    /// alargar su fin y la Actividad, que no eligen un primer día de ajuste.
    /// </summary>
    [Fact]
    public void ExigirAjustable_no_mira_el_inicio_del_contrato()
    {
        var contrato = Contrato(Fin);

        FluentActions.Invoking(() => contrato.ExigirAjustable(Inicio.AddDays(-1), null)).Should().NotThrow();
    }

    /// <summary>ExigirAjustableDesde conserva la guarda del estado y la del fin contratado.</summary>
    [Fact]
    public void ExigirAjustableDesde_conserva_las_guardas_del_estado_y_del_fin()
    {
        FluentActions.Invoking(() => Contrato(Fin).ExigirAjustableDesde(Inicio, Fin.AddDays(1)))
            .Should().Throw<ArgumentException>().Which.Message.Should().StartWith("Las fechas no pasan del fin del contrato de acceso.");
        FluentActions.Invoking(() => EnEstado(EstadoContratoAcceso.Finalizado).ExigirAjustableDesde(Inicio, null))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Crear_conserva_las_coordenadas_y_nace_abierto_y_activo()
    {
        var cliente = Guid.NewGuid();
        var centro = Guid.NewGuid();
        var contratista = Guid.NewGuid();

        var contrato = ContratoAcceso.Crear(cliente, centro, contratista, Inicio, Fin, "Mantenimiento anual");

        contrato.ClienteEmpresarialId.Should().Be(cliente);
        contrato.CentroId.Should().Be(centro);
        contrato.EmpresaContratistaId.Should().Be(contratista);
        contrato.FechaInicio.Should().Be(Inicio);
        contrato.FechaFin.Should().Be(Fin);
        contrato.Notas.Should().Be("Mantenimiento anual");
        contrato.EstaAbierto.Should().BeTrue();
        contrato.FechaCierreReal.Should().BeNull();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        contrato.Condiciones.Should().Be(CondicionesContratoAcceso.SinFijar);
        contrato.HistorialVigencia.Should().BeEmpty();
    }

    [Fact]
    public void Crear_pendiente_de_confirmar_nace_abierto_y_sin_dar_acceso()
    {
        var contrato = Contrato(Fin, pendiente: true);

        contrato.Estado.Should().Be(EstadoContratoAcceso.PendienteDeConfirmar);
        contrato.EstaAbierto.Should().BeTrue();
        contrato.VigenteEn(Inicio).Should().BeFalse("X-1: hasta confirmar no da acceso");
        CoincideConLaExpresion(contrato, Inicio);
    }

    [Fact]
    public void Crear_con_condiciones_las_guarda()
    {
        var condiciones = new CondicionesContratoAcceso(
            TipoContratoAcceso.Obra, PropiaActividadContrato.Si, 2, 10, 1, "  Aforo de la nave  ");

        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, Fin, null, condiciones);

        contrato.Tipo.Should().Be(TipoContratoAcceso.Obra);
        contrato.PropiaActividad.Should().Be(PropiaActividadContrato.Si);
        contrato.NivelMaxSubcontrata.Should().Be(2);
        contrato.CupoTrabajadores.Should().Be(10);
        contrato.CupoSubcontratas.Should().Be(1);
        contrato.MotivoCupo.Should().Be("Aforo de la nave");
        contrato.Condiciones.Should().Be(condiciones);
    }

    [Fact]
    public void Crear_exige_las_tres_coordenadas()
    {
        var id = Guid.NewGuid();

        FluentActions.Invoking(() => ContratoAcceso.Crear(Guid.Empty, id, Guid.NewGuid(), Inicio, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("clienteEmpresarialId");
        FluentActions.Invoking(() => ContratoAcceso.Crear(id, Guid.Empty, Guid.NewGuid(), Inicio, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("centroId");
        FluentActions.Invoking(() => ContratoAcceso.Crear(id, Guid.NewGuid(), Guid.Empty, Inicio, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("empresaContratistaId");
    }

    [Fact]
    public void La_Empresa_contratista_no_puede_ser_el_propio_Cliente_empresarial()
    {
        var cliente = Guid.NewGuid();

        FluentActions.Invoking(() => ContratoAcceso.Crear(cliente, Guid.NewGuid(), cliente, Inicio, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("empresaContratistaId");
    }

    [Fact]
    public void El_fin_no_puede_ser_anterior_al_inicio_al_crear_ni_al_actualizar()
    {
        FluentActions.Invoking(() => Contrato(Inicio.AddDays(-1)))
            .Should().Throw<ArgumentException>().WithParameterName("fechaFin");

        var contrato = Contrato(Fin);
        FluentActions.Invoking(() => contrato.Actualizar(Inicio.AddDays(-1), CambioNotasContrato.Conservar, Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("fechaFin");
        contrato.FechaFin.Should().Be(Fin, "un cambio rechazado no toca el contrato");
        contrato.HistorialVigencia.Should().BeEmpty();

        // El mismo día de inicio sí vale: un contrato de un día.
        Contrato(Inicio).FechaFin.Should().Be(Inicio);
    }

    [Fact]
    public void Las_notas_no_pasan_del_maximo()
    {
        var limite = new string('a', ContratoAcceso.LongitudMaximaNotas);
        Contrato(notas: limite).Notas.Should().Be(limite);

        FluentActions.Invoking(() => Contrato(notas: limite + "a"))
            .Should().Throw<ArgumentException>().WithParameterName("notas");
        FluentActions.Invoking(() => Contrato().Actualizar(null, CambioNotasContrato.Fijar(limite + "a"), Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("notas");
    }

    [Fact]
    public void Actualizar_cambia_el_fin_y_las_notas_y_deja_el_cambio_de_fin_en_el_historial()
    {
        var contrato = Contrato(Fin, "Antes");

        contrato.Actualizar(null, CambioNotasContrato.Fijar("Después"), Usuario, Ahora);

        contrato.FechaFin.Should().BeNull();
        contrato.Notas.Should().Be("Después");
        var cambio = contrato.HistorialVigencia.Should().ContainSingle().Subject;
        cambio.ContratoAccesoId.Should().Be(contrato.Id);
        cambio.FechaFinAnterior.Should().Be(Fin);
        cambio.FechaFinNueva.Should().BeNull();
        cambio.Origen.Should().Be(OrigenCambioVigencia.Edicion);
        cambio.RegistradoPorUsuarioId.Should().Be(Usuario);
        cambio.RegistradoEnUtc.Should().Be(Ahora);
    }

    [Fact]
    public void Conservar_al_cambiar_el_fin_y_vaciar_expresamente_son_operaciones_distintas()
    {
        var contrato = Contrato(Fin, "Antes");
        contrato.Actualizar(null, CambioNotasContrato.Conservar, Usuario, Ahora);
        contrato.Notas.Should().Be("Antes");
        contrato.FechaFin.Should().BeNull();

        contrato.Actualizar(null, CambioNotasContrato.Fijar(null), Usuario, Ahora);
        contrato.Notas.Should().BeNull();
        contrato.HistorialVigencia.Should().ContainSingle();
    }

    [Fact]
    public void Finalizado_no_admite_ni_vaciar_las_notas_ni_editar_el_fin_conservandolas()
    {
        var contrato = Contrato(Fin, "Antes");
        contrato.Finalizar(Inicio);

        FluentActions.Invoking(() => contrato.Actualizar(Fin, CambioNotasContrato.Fijar(null), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => contrato.Actualizar(null, CambioNotasContrato.Conservar, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>();
        contrato.Notas.Should().Be("Antes");
        contrato.FechaFin.Should().Be(Fin);
    }

    [Fact]
    public void Actualizar_sin_cambiar_el_fin_no_escribe_historial()
    {
        var contrato = Contrato(Fin, "Antes");

        contrato.Actualizar(Fin, CambioNotasContrato.Fijar("Después"), Usuario, Ahora);

        contrato.Notas.Should().Be("Después");
        contrato.HistorialVigencia.Should().BeEmpty();
    }

    [Fact]
    public void Un_cambio_de_fin_exige_quien_lo_hace()
    {
        var contrato = Contrato(Fin);

        FluentActions.Invoking(() => contrato.Actualizar(Fin.AddDays(1), CambioNotasContrato.Conservar, Guid.Empty, Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("registradoPorUsuarioId");
        contrato.FechaFin.Should().Be(Fin);
        contrato.HistorialVigencia.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    public void Renovar_amplia_el_fin_sin_cambiar_de_estado_y_lo_deja_en_el_historial(EstadoContratoAcceso estado)
    {
        var contrato = EnEstado(estado);
        var nuevoFin = Fin.AddMonths(6);

        contrato.Renovar(nuevoFin, Usuario, Ahora);

        contrato.FechaFin.Should().Be(nuevoFin);
        contrato.Estado.Should().Be(estado, "Prorrogado no es un estado: es Renovar (duda 3)");
        var cambio = contrato.HistorialVigencia.Should().ContainSingle().Subject;
        cambio.FechaFinAnterior.Should().Be(Fin);
        cambio.FechaFinNueva.Should().Be(nuevoFin);
        cambio.Origen.Should().Be(OrigenCambioVigencia.Renovacion);
    }

    [Fact]
    public void Renovar_dos_veces_deja_dos_entradas_encadenadas()
    {
        var contrato = Contrato(Fin);

        contrato.Renovar(Fin.AddMonths(1), Usuario, Ahora);
        contrato.Renovar(Fin.AddMonths(2), Usuario, Ahora.AddDays(1));

        contrato.HistorialVigencia.Select(h => (h.FechaFinAnterior, h.FechaFinNueva)).Should().Equal(
            (Fin, Fin.AddMonths(1)), (Fin.AddMonths(1), Fin.AddMonths(2)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Renovar_a_un_fin_no_posterior_lanza(int dias)
    {
        var contrato = Contrato(Fin);

        FluentActions.Invoking(() => contrato.Renovar(Fin.AddDays(dias), Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("nuevaFechaFin");
        contrato.FechaFin.Should().Be(Fin);
        contrato.HistorialVigencia.Should().BeEmpty();
    }

    [Fact]
    public void Renovar_un_contrato_indefinido_lanza()
    {
        var contrato = Contrato();

        FluentActions.Invoking(() => contrato.Renovar(Fin, Usuario, Ahora)).Should().Throw<InvalidOperationException>();
        contrato.FechaFin.Should().BeNull();
        contrato.HistorialVigencia.Should().BeEmpty();
    }

    // ── Máquina de estados: la matriz entera, transición por transición ────────────────────────────────────────────

    /// <summary>Las transiciones válidas de cada acción; cualquier otro estado de origen lanza y no toca el contrato.</summary>
    private static readonly Dictionary<string, (EstadoContratoAcceso[] Desde, EstadoContratoAcceso Hacia, Action<ContratoAcceso> Accion)> Acciones = new()
    {
        ["Confirmar"] = ([EstadoContratoAcceso.PendienteDeConfirmar], EstadoContratoAcceso.Activo, c => c.ConfirmarPorTenantContratista()),
        ["Rechazar"] = ([EstadoContratoAcceso.PendienteDeConfirmar], EstadoContratoAcceso.Rechazado, c => c.RechazarPorTenantContratista()),
        ["Suspender"] = ([EstadoContratoAcceso.Activo], EstadoContratoAcceso.Suspendido, c => c.Suspender()),
        ["Reanudar"] = ([EstadoContratoAcceso.Suspendido], EstadoContratoAcceso.Activo, c => c.Reanudar()),
        // Desde Suspendido, ya empezado (DECISION_LOG 2026-12-06): el estado efectivo es Finalizado aunque la columna siga en
        // Suspendido (lo prueba Finalizar_un_Suspendido_ya_empezado_lo_cierra_sin_devolverle_el_acceso).
        ["Finalizar"] = ([EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido], EstadoContratoAcceso.Finalizado,
            c => c.Finalizar(Inicio.AddDays(10), Inicio.AddDays(10))),
        ["Cancelar"] = ([EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo], EstadoContratoAcceso.Cancelado,
            c => c.Cancelar(Inicio.AddDays(-1), tieneActividad: false)),
    };

    public static TheoryData<string, EstadoContratoAcceso> AccionPorEstado()
    {
        var datos = new TheoryData<string, EstadoContratoAcceso>();
        foreach (var accion in Acciones.Keys)
            foreach (var estado in Enum.GetValues<EstadoContratoAcceso>())
                datos.Add(accion, estado);
        return datos;
    }

    [Theory]
    [MemberData(nameof(AccionPorEstado))]
    public void Cada_accion_solo_sale_de_sus_estados_permitidos(string accion, EstadoContratoAcceso desde)
    {
        var (permitidos, hacia, ejecutar) = Acciones[accion];
        var contrato = EnEstado(desde);
        var cierreAntes = contrato.FechaCierreReal;

        if (permitidos.Contains(desde))
        {
            ejecutar(contrato);
            contrato.EstadoEfectivo.Should().Be(hacia);
        }
        else
        {
            FluentActions.Invoking(() => ejecutar(contrato)).Should().Throw<InvalidOperationException>();
            contrato.Estado.Should().Be(desde, "una transición rechazada no toca el contrato");
            contrato.FechaCierreReal.Should().Be(cierreAntes);
        }
    }

    [Theory]
    [MemberData(nameof(TodosLosEstados))]
    public void Renovar_solo_desde_Activo_o_Suspendido(EstadoContratoAcceso desde)
    {
        var contrato = EnEstado(desde);
        var accion = () => contrato.Renovar(Fin.AddMonths(1), Usuario, Ahora);

        if (desde is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido)
            accion();
        else
        {
            accion.Should().Throw<InvalidOperationException>();
            contrato.FechaFin.Should().Be(Fin);
            contrato.HistorialVigencia.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true)]
    [InlineData(EstadoContratoAcceso.Activo, true)]
    [InlineData(EstadoContratoAcceso.Suspendido, true)]
    [InlineData(EstadoContratoAcceso.Finalizado, false)]
    [InlineData(EstadoContratoAcceso.Cancelado, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, false)]
    public void EstaAbierto_solo_en_los_estados_no_finales(EstadoContratoAcceso estado, bool abierto) =>
        EnEstado(estado).EstaAbierto.Should().Be(abierto);

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, false)]
    [InlineData(EstadoContratoAcceso.Activo, true)]
    [InlineData(EstadoContratoAcceso.Suspendido, false)]
    [InlineData(EstadoContratoAcceso.Finalizado, true)]
    [InlineData(EstadoContratoAcceso.Cancelado, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, false)]
    public void Solo_Activo_y_Finalizado_dan_acceso_en_su_periodo(EstadoContratoAcceso estado, bool vigente)
    {
        var contrato = EnEstado(estado);

        // El día de inicio está dentro del periodo de todos, también del Finalizado (cierre a los cinco días).
        contrato.VigenteEn(Inicio).Should().Be(vigente);
        CoincideConLaExpresion(contrato, Inicio);
    }

    [Theory]
    [InlineData(0, 0)]   // el día de inicio, cierre hoy
    [InlineData(5, 0)]   // ya empezado, cierre hoy
    [InlineData(5, 10)]  // ya empezado, cierre futuro
    public void Finalizar_un_Suspendido_ya_empezado_lo_cierra_sin_devolverle_el_acceso(int diasDesdeElInicio, int diasHastaElCierre)
    {
        // DECISION_LOG 2026-12-06: un Suspendido ya empezado se finaliza como un Activo. Pero un Finalizado da acceso hasta su
        // cierre real, así que pasarlo a Finalizado le devolvería el acceso que la suspensión le retiró: conserva Suspendido.
        var hoy = Inicio.AddDays(diasDesdeElInicio);
        var cierre = hoy.AddDays(diasHastaElCierre);
        var contrato = EnEstado(EstadoContratoAcceso.Suspendido);
        var auditable = (IAccionAuditoriaPropia)contrato;

        contrato.Finalizar(cierre, hoy);

        contrato.FechaCierreReal.Should().Be(cierre);
        contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado, "se muestra y se trata como Finalizado");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Suspendido, "la columna se queda en Suspendido para no dar acceso");
        contrato.EstaAbierto.Should().BeFalse();
        auditable.ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionFinalizado, "la misma acción que finalizar un Activo");
        foreach (var dia in new[] { Inicio, hoy, cierre })
        {
            contrato.VigenteEn(dia).Should().BeFalse("la suspensión sigue retirando el acceso, también hasta el cierre real");
            CoincideConLaExpresion(contrato, dia);
        }

        // Final, como cualquier Finalizado: no se reanuda ni se vuelve a finalizar, que le devolverían el acceso.
        FluentActions.Invoking(contrato.Reanudar).Should().Throw<InvalidOperationException>()
            .WithMessage("Un contrato de acceso en estado Finalizado no se puede reanudar.");
        FluentActions.Invoking(() => contrato.Finalizar(cierre.AddDays(1), hoy)).Should().Throw<InvalidOperationException>();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        contrato.FechaCierreReal.Should().Be(cierre);
    }

    [Theory]
    [InlineData(0)]   // cierre el día de inicio
    [InlineData(10)]  // cierre después del inicio
    public void Finalizar_un_Suspendido_que_aun_no_ha_empezado_lanza_como_hasta_ahora(int diasDesdeElInicioAlCierre)
    {
        // Antes de empezar no hay nada que finalizar: su baja es Eliminar. El cierre válido no lo salva.
        var hoy = Inicio.AddDays(-1);
        var contrato = EnEstado(EstadoContratoAcceso.Suspendido);
        var auditable = (IAccionAuditoriaPropia)contrato;

        auditable.ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionSuspendido);
        FluentActions.Invoking(() => contrato.Finalizar(Inicio.AddDays(diasDesdeElInicioAlCierre), hoy))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("Un contrato de acceso suspendido que aún no ha empezado no se puede finalizar: se elimina.");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        contrato.FechaCierreReal.Should().BeNull();
        contrato.EstaAbierto.Should().BeTrue();
        auditable.ConsumirAccionAuditoria().Should().BeNull("una transición rechazada no pide acción de auditoría");
    }

    [Fact]
    public void Finalizar_un_Suspendido_sin_saber_que_dia_es_hoy_lanza_porque_no_sabe_si_empezo()
    {
        var contrato = EnEstado(EstadoContratoAcceso.Suspendido);

        FluentActions.Invoking(() => contrato.Finalizar(Inicio.AddDays(5))).Should().Throw<InvalidOperationException>();
        contrato.FechaCierreReal.Should().BeNull();
        contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Suspendido);
    }

    [Theory]
    [InlineData(-1)]  // hoy antes del inicio: un Activo se finalizaba igual, con su cierre no anterior al inicio
    [InlineData(5)]
    public void Finalizar_un_Activo_sigue_igual_pasa_a_Finalizado_y_da_acceso_hasta_el_cierre(int diasDesdeElInicio)
    {
        var contrato = Contrato();
        var auditable = (IAccionAuditoriaPropia)contrato;
        var cierre = Inicio.AddDays(10);

        contrato.Finalizar(cierre, Inicio.AddDays(diasDesdeElInicio));

        contrato.Estado.Should().Be(EstadoContratoAcceso.Finalizado);
        contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
        contrato.FechaCierreReal.Should().Be(cierre);
        contrato.VigenteEn(cierre).Should().BeTrue();
        contrato.VigenteEn(cierre.AddDays(1)).Should().BeFalse();
        auditable.ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionFinalizado);
    }

    [Fact]
    public void Finalizar_dos_veces_lanza()
    {
        var contrato = Contrato();
        contrato.Finalizar(Inicio.AddDays(5));

        FluentActions.Invoking(() => contrato.Finalizar(Inicio.AddDays(6)))
            .Should().Throw<InvalidOperationException>();
        contrato.FechaCierreReal.Should().Be(Inicio.AddDays(5));
    }

    [Fact]
    public void Finalizar_antes_del_inicio_lanza()
    {
        var contrato = Contrato();

        FluentActions.Invoking(() => contrato.Finalizar(Inicio.AddDays(-1)))
            .Should().Throw<ArgumentException>().WithParameterName("fechaCierre");
        contrato.EstaAbierto.Should().BeTrue();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);

        // El mismo día de inicio sí vale.
        contrato.Finalizar(Inicio);
        contrato.FechaCierreReal.Should().Be(Inicio);
        contrato.Estado.Should().Be(EstadoContratoAcceso.Finalizado);
    }

    [Fact]
    public void Cancelar_el_dia_de_inicio_o_despues_lanza_porque_ya_empezo()
    {
        var contrato = Contrato(Fin);

        FluentActions.Invoking(() => contrato.Cancelar(Inicio, tieneActividad: false)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => contrato.Cancelar(Inicio.AddDays(1), tieneActividad: false)).Should().Throw<InvalidOperationException>();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
    }

    [Fact]
    public void Cancelar_con_actividad_lanza()
    {
        var contrato = Contrato(Fin);

        FluentActions.Invoking(() => contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: true))
            .Should().Throw<InvalidOperationException>();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
    }

    // DN1 (DECISION_LOG 2026-11-15): solo se elimina un contrato Cancelado o que no ha empezado.

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar)]
    [InlineData(EstadoContratoAcceso.Activo)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    [InlineData(EstadoContratoAcceso.Rechazado)]
    public void Eliminar_antes_del_inicio_marca_el_contrato_como_eliminado_sin_cambiar_su_estado(EstadoContratoAcceso estado)
    {
        var contrato = EnEstado(estado);

        contrato.Eliminar(Inicio.AddDays(-1), Usuario);

        contrato.EstaEliminado.Should().BeTrue();
        contrato.EliminadoPorUsuarioId.Should().Be(Usuario);
        contrato.Estado.Should().Be(estado, "eliminar no es una transición de estado");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar)]
    [InlineData(EstadoContratoAcceso.Activo)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    [InlineData(EstadoContratoAcceso.Rechazado)]
    [InlineData(EstadoContratoAcceso.Finalizado)]
    public void Eliminar_el_dia_de_inicio_o_despues_lanza_salvo_que_este_cancelado(EstadoContratoAcceso estado)
    {
        var contrato = EnEstado(estado);

        FluentActions.Invoking(() => contrato.Eliminar(Inicio, Usuario)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => contrato.Eliminar(Inicio.AddDays(30), Usuario)).Should().Throw<InvalidOperationException>();
        contrato.EstaEliminado.Should().BeFalse();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(30)]
    public void Eliminar_un_contrato_cancelado_cabe_antes_el_dia_de_inicio_y_despues(int diasDesdeElInicio)
    {
        var contrato = EnEstado(EstadoContratoAcceso.Cancelado);

        contrato.Eliminar(Inicio.AddDays(diasDesdeElInicio), Usuario);

        contrato.EstaEliminado.Should().BeTrue();
        contrato.EliminadoPorUsuarioId.Should().Be(Usuario);
    }

    [Fact]
    public void Un_contrato_cancelado_no_da_acceso_tampoco_desde_su_inicio()
    {
        var contrato = EnEstado(EstadoContratoAcceso.Cancelado);

        contrato.VigenteEn(Inicio).Should().BeFalse();
        contrato.VigenteEn(Fin).Should().BeFalse();
        contrato.FechaCierreReal.Should().BeNull("Cancelar no es cerrar: no hubo periodo");
        CoincideConLaExpresion(contrato, Fin);
    }

    [Fact]
    public void Un_contrato_reanudado_vuelve_a_dar_acceso()
    {
        var contrato = EnEstado(EstadoContratoAcceso.Suspendido);

        contrato.Reanudar();

        contrato.VigenteEn(Inicio).Should().BeTrue();
        CoincideConLaExpresion(contrato, Inicio);
    }

    // ── Cierre de la versión anterior durante el relevo azul/verde ───────────────────────────────────────────────────

    /// <summary>
    /// Lo que deja el <c>Cerrar</c> de la versión anterior a B-05: el cierre real escrito y la columna <c>Estado</c> en su
    /// DEFAULT 'Activo' (o el estado que tuviera), porque esa versión no la conoce.
    /// </summary>
    private static ContratoAcceso CerradoPorLaVersionAnterior(EstadoContratoAcceso estado = EstadoContratoAcceso.Activo)
    {
        var contrato = EnEstado(estado);
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, Inicio.AddDays(5));
        contrato.Estado.Should().Be(estado, "la versión anterior no toca la columna Estado");
        return contrato;
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    public void Un_contrato_cerrado_por_la_version_anterior_es_Finalizado_a_efectos_del_dominio(EstadoContratoAcceso guardado)
    {
        var contrato = CerradoPorLaVersionAnterior(guardado);

        contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
        contrato.EstaAbierto.Should().BeFalse();
        contrato.VigenteEn(Inicio.AddDays(5)).Should().Be(guardado == EstadoContratoAcceso.Activo, "da acceso hasta el cierre, como antes");
        contrato.VigenteEn(Inicio.AddDays(6)).Should().BeFalse("y nunca después del cierre");
        CoincideConLaExpresion(contrato, Inicio.AddDays(5));
    }

    [Fact]
    public void Un_contrato_cerrado_por_la_version_anterior_no_admite_ninguna_transicion()
    {
        foreach (var (nombre, (_, _, ejecutar)) in Acciones)
        {
            var contrato = CerradoPorLaVersionAnterior();
            FluentActions.Invoking(() => ejecutar(contrato)).Should().Throw<InvalidOperationException>(nombre);
            contrato.Estado.Should().Be(EstadoContratoAcceso.Activo, nombre);
            contrato.FechaCierreReal.Should().Be(Inicio.AddDays(5), nombre);
        }

        var otro = CerradoPorLaVersionAnterior();
        FluentActions.Invoking(() => otro.Renovar(Fin.AddMonths(1), Usuario, Ahora)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => otro.Actualizar(Fin.AddMonths(1), CambioNotasContrato.Conservar, Usuario, Ahora)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => otro.Actualizar(Fin, CambioNotasContrato.Fijar("Notas"), Usuario, Ahora)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => otro.FijarCondiciones(CondicionesContratoAcceso.SinFijar)).Should().Throw<InvalidOperationException>();
        otro.FechaFin.Should().Be(Fin);
        otro.HistorialVigencia.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar)]
    [InlineData(EstadoContratoAcceso.Cancelado)]
    [InlineData(EstadoContratoAcceso.Rechazado)]
    public void Un_cierre_de_la_version_anterior_en_un_estado_sin_periodo_no_lo_convierte_en_Finalizado(EstadoContratoAcceso guardado)
    {
        var contrato = CerradoPorLaVersionAnterior(guardado);

        contrato.EstadoEfectivo.Should().Be(guardado);
        contrato.EstaAbierto.Should().BeFalse();
        contrato.VigenteEn(Inicio).Should().BeFalse("ni Pendiente, ni Cancelado, ni Rechazado dan acceso nunca");
        CoincideConLaExpresion(contrato, Inicio);
        foreach (var (nombre, (_, _, ejecutar)) in Acciones)
            FluentActions.Invoking(() => ejecutar(contrato)).Should().Throw<InvalidOperationException>(nombre);
        contrato.Estado.Should().Be(guardado);
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, "PendienteDeConfirmar")]
    [InlineData(EstadoContratoAcceso.Cancelado, "Cancelado")]
    [InlineData(EstadoContratoAcceso.Rechazado, "Rechazado")]
    [InlineData(EstadoContratoAcceso.Activo, "Finalizado")]
    public void Finalizar_un_contrato_con_cierre_de_la_version_anterior_nombra_su_estado_efectivo(
        EstadoContratoAcceso guardado, string estadoEnElMensaje)
    {
        var contrato = CerradoPorLaVersionAnterior(guardado);

        FluentActions.Invoking(() => contrato.Finalizar(Inicio.AddDays(6)))
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"Un contrato de acceso en estado {estadoEnElMensaje} no se puede finalizar.");
        contrato.FechaCierreReal.Should().Be(Inicio.AddDays(5));
    }

    [Theory]
    [MemberData(nameof(TodosLosEstados))]
    public void Sin_cierre_real_el_estado_efectivo_es_el_guardado(EstadoContratoAcceso estado)
    {
        var contrato = EnEstado(estado);

        contrato.EstadoEfectivo.Should().Be(estado);
    }

    // ── Guardas de Editar y Fijar condiciones ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true, false)]
    [InlineData(EstadoContratoAcceso.Activo, true, true)]
    [InlineData(EstadoContratoAcceso.Suspendido, true, false)]
    [InlineData(EstadoContratoAcceso.Finalizado, false, false)]
    [InlineData(EstadoContratoAcceso.Cancelado, false, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, false, false)]
    public void Editar_las_notas_solo_en_un_contrato_abierto_y_el_fin_solo_en_uno_Activo(
        EstadoContratoAcceso estado, bool notas, bool fin)
    {
        var soloNotas = EnEstado(estado);
        var editarNotas = () => soloNotas.Actualizar(Fin, CambioNotasContrato.Fijar("Nueva nota"), Usuario, Ahora);
        if (notas)
        {
            editarNotas();
            soloNotas.Notas.Should().Be("Nueva nota");
        }
        else
        {
            editarNotas.Should().Throw<InvalidOperationException>();
            soloNotas.Notas.Should().BeNull();
        }

        foreach (var nuevoFin in new DateOnly?[] { Fin.AddMonths(2), Fin.AddDays(-5), null })
        {
            var contrato = EnEstado(estado);
            var cambiarFin = () => contrato.Actualizar(nuevoFin, CambioNotasContrato.Conservar, Usuario, Ahora);
            if (fin)
            {
                cambiarFin();
                contrato.FechaFin.Should().Be(nuevoFin);
            }
            else
            {
                cambiarFin.Should().Throw<InvalidOperationException>("un contrato que no está Activo no cambia su fin al editarlo: la vía es Renovar");
                contrato.FechaFin.Should().Be(Fin);
                contrato.HistorialVigencia.Should().BeEmpty();
            }
        }
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true)]
    [InlineData(EstadoContratoAcceso.Activo, true)]
    [InlineData(EstadoContratoAcceso.Suspendido, false)]
    [InlineData(EstadoContratoAcceso.Finalizado, false)]
    [InlineData(EstadoContratoAcceso.Cancelado, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, false)]
    public void FijarCondiciones_solo_en_un_contrato_Pendiente_de_confirmar_o_Activo(EstadoContratoAcceso estado, bool permitido)
    {
        var contrato = EnEstado(estado);
        var condiciones = new CondicionesContratoAcceso(TipoContratoAcceso.Obra, null, 2, 5, null, "Aforo");
        var fijar = () => contrato.FijarCondiciones(condiciones);

        if (permitido)
        {
            fijar();
            contrato.Condiciones.Should().Be(condiciones);
        }
        else
        {
            fijar.Should().Throw<InvalidOperationException>();
            contrato.Condiciones.Should().Be(CondicionesContratoAcceso.SinFijar);
        }
    }

    // ── Acción de negocio en la auditoría (plan § 7) ─────────────────────────────────────────────────────────────────

    public static TheoryData<string, string> AccionDeAuditoria() => new()
    {
        { "Renovar", RegistroAuditoria.AccionRenovado },
        { "Suspender", RegistroAuditoria.AccionSuspendido },
        { "Reanudar", RegistroAuditoria.AccionReanudado },
        { "Cancelar", RegistroAuditoria.AccionCancelado },
        { "Finalizar", RegistroAuditoria.AccionFinalizado },
        { "FijarCondiciones", RegistroAuditoria.AccionCondicionesFijadas },
    };

    [Theory]
    [MemberData(nameof(AccionDeAuditoria))]
    public void Cada_accion_de_negocio_pide_su_accion_de_auditoria_una_sola_vez(string accion, string esperada)
    {
        var contrato = Contrato(Fin);
        var auditable = (IAccionAuditoriaPropia)contrato;
        auditable.ConsumirAccionAuditoria().Should().BeNull("el alta es «Creado», sin acción propia");

        switch (accion)
        {
            case "Renovar": contrato.Renovar(Fin.AddMonths(1), Usuario, Ahora); break;
            case "Suspender": contrato.Suspender(); break;
            case "Reanudar":
                contrato.Suspender();
                auditable.ConsumirAccionAuditoria();
                contrato.Reanudar();
                break;
            case "Cancelar": contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: false); break;
            case "Finalizar": contrato.Finalizar(Inicio.AddDays(5)); break;
            case "FijarCondiciones":
                contrato.FijarCondiciones(new CondicionesContratoAcceso(TipoContratoAcceso.Puntual, null, null, null, null, null))
                    .Should().BeTrue();
                break;
        }

        auditable.ConsumirAccionAuditoria().Should().Be(esperada);
        auditable.ConsumirAccionAuditoria().Should().BeNull("la marca es de un solo uso");
    }

    [Fact]
    public void Editar_y_una_transicion_rechazada_no_piden_accion_propia()
    {
        var contrato = Contrato(Fin);
        var auditable = (IAccionAuditoriaPropia)contrato;

        contrato.Actualizar(Fin.AddDays(1), CambioNotasContrato.Fijar("Notas"), Usuario, Ahora);
        auditable.ConsumirAccionAuditoria().Should().BeNull("Editar queda como «Modificado»");

        contrato.Finalizar(Inicio.AddDays(5));
        auditable.ConsumirAccionAuditoria();
        FluentActions.Invoking(() => contrato.Renovar(Fin.AddMonths(1), Usuario, Ahora)).Should().Throw<InvalidOperationException>();
        auditable.ConsumirAccionAuditoria().Should().BeNull();
    }

    // ── Vigencia por fechas ──────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(-1, false)] // el día antes del inicio
    [InlineData(0, true)]   // el día de inicio
    [InlineData(30, true)]  // el día de fin
    [InlineData(31, false)] // el día después del fin
    public void VigenteEn_cuenta_el_inicio_y_el_fin_como_vigentes(int diasDesdeInicio, bool vigente)
    {
        var contrato = Contrato(Fin);
        var fecha = Inicio.AddDays(diasDesdeInicio);

        contrato.VigenteEn(fecha).Should().Be(vigente);
        CoincideConLaExpresion(contrato, fecha);
    }

    [Fact]
    public void VigenteEn_con_fin_indefinido_sigue_vigente_en_un_futuro_lejano()
    {
        var contrato = Contrato();
        var lejano = new DateOnly(2099, 12, 31);

        contrato.VigenteEn(lejano).Should().BeTrue();
        contrato.VigenteEn(Inicio.AddDays(-1)).Should().BeFalse();
        CoincideConLaExpresion(contrato, lejano);
    }

    [Fact]
    public void VigenteEn_cuenta_el_dia_de_cierre_y_no_el_siguiente_aunque_el_fin_contratado_no_haya_llegado()
    {
        var contrato = Contrato(Fin);
        var cierre = Inicio.AddDays(10);

        contrato.Finalizar(cierre);

        contrato.VigenteEn(cierre).Should().BeTrue();
        contrato.VigenteEn(cierre.AddDays(1)).Should().BeFalse();
        contrato.VigenteEn(Fin).Should().BeFalse();
        CoincideConLaExpresion(contrato, cierre);
        CoincideConLaExpresion(contrato, cierre.AddDays(1));
    }

    [Fact]
    public void Un_contrato_eliminado_no_esta_vigente()
    {
        var contrato = Contrato();

        contrato.MarcarComoEliminado(Guid.NewGuid());

        contrato.VigenteEn(Inicio).Should().BeFalse();
        CoincideConLaExpresion(contrato, Inicio);
    }

    // ── Condiciones: tipo, propia actividad, nivel y cupos ───────────────────────────────────────────────────────────

    [Fact]
    public void FijarCondiciones_sustituye_las_anteriores_de_una_vez()
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, Fin, null,
            new CondicionesContratoAcceso(TipoContratoAcceso.Fijo, PropiaActividadContrato.No, 1, 5, null, "Turno de noche"));

        contrato.FijarCondiciones(CondicionesContratoAcceso.SinFijar).Should().BeTrue();

        contrato.Condiciones.Should().Be(CondicionesContratoAcceso.SinFijar);
        contrato.MotivoCupo.Should().BeNull();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar)]
    [InlineData(EstadoContratoAcceso.Activo)]
    public void FijarCondiciones_identicas_no_cambia_nada_ni_pide_accion_de_auditoria(EstadoContratoAcceso estado)
    {
        // Sin cambio, EF no actualiza la fila y el interceptor consumiría la marca sin escribir auditoría.
        var contrato = EnEstado(estado);
        var auditable = (IAccionAuditoriaPropia)contrato;
        var condiciones = new CondicionesContratoAcceso(TipoContratoAcceso.Obra, PropiaActividadContrato.Si, 2, 5, null, "Aforo");
        contrato.FijarCondiciones(condiciones).Should().BeTrue();
        auditable.ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionCondicionesFijadas);

        // Iguales en valor, aunque sea otra instancia y el motivo llegue con espacios que el constructor recorta.
        contrato.FijarCondiciones(new CondicionesContratoAcceso(TipoContratoAcceso.Obra, PropiaActividadContrato.Si, 2, 5, null, " Aforo "))
            .Should().BeFalse();
        auditable.ConsumirAccionAuditoria().Should().BeNull("sin cambio no hay acción que auditar");
        contrato.Condiciones.Should().Be(condiciones);

        // Basta con que cambie un solo valor para que vuelva a ser una acción.
        contrato.FijarCondiciones(new CondicionesContratoAcceso(TipoContratoAcceso.Obra, PropiaActividadContrato.Si, 2, 5, 1, "Aforo"))
            .Should().BeTrue();
        auditable.ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionCondicionesFijadas);
    }

    [Fact]
    public void FijarCondiciones_identicas_en_un_estado_que_no_lo_admite_sigue_siendo_transicion_no_permitida()
    {
        var contrato = EnEstado(EstadoContratoAcceso.Suspendido);

        FluentActions.Invoking(() => contrato.FijarCondiciones(CondicionesContratoAcceso.SinFijar))
            .Should().Throw<InvalidOperationException>("la guarda de estado va antes que la de sin cambios");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void El_nivel_de_subcontrata_admite_de_cero_al_maximo(int nivel) =>
        new CondicionesContratoAcceso(null, null, nivel, null, null, null).NivelMaxSubcontrata.Should().Be(nivel);

    // DECISION_LOG 3585: hasta 5 niveles, 3 por defecto. Literales a propósito: si alguien mueve la constante, esto lo dice.
    [Fact]
    public void El_nivel_de_subcontrata_llega_hasta_5_y_propone_3()
    {
        CondicionesContratoAcceso.NivelSubcontrataMaximo.Should().Be(5);
        CondicionesContratoAcceso.NivelSubcontrataPorDefecto.Should().Be(3);
        CondicionesContratoAcceso.SinFijar.NivelMaxSubcontrata.Should().BeNull("el valor por defecto no rellena el «sin fijar»");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(6)]
    public void El_nivel_de_subcontrata_fuera_de_rango_lanza(int nivel) =>
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, nivel, null, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("nivelMaxSubcontrata");

    [Fact]
    public void Un_cupo_negativo_lanza()
    {
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, null, -1, null, "x"))
            .Should().Throw<ArgumentException>().WithParameterName("cupoTrabajadores");
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, null, null, -1, "x"))
            .Should().Throw<ArgumentException>().WithParameterName("cupoSubcontratas");
    }

    [Fact]
    public void El_cupo_cero_es_un_cupo_y_exige_motivo() =>
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, null, 0, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("motivoCupo");

    [Theory]
    [InlineData(5, null)]
    [InlineData(null, 2)]
    public void Con_cupo_el_motivo_es_obligatorio(int? trabajadores, int? subcontratas)
    {
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, null, trabajadores, subcontratas, null))
            .Should().Throw<ArgumentException>().WithParameterName("motivoCupo");
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, null, trabajadores, subcontratas, "   "))
            .Should().Throw<ArgumentException>().WithParameterName("motivoCupo");
    }

    [Fact]
    public void Sin_cupo_no_hay_motivo() =>
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, null, null, null, "Sin sentido"))
            .Should().Throw<ArgumentException>().WithParameterName("motivoCupo");

    [Fact]
    public void El_motivo_del_cupo_no_pasa_del_maximo()
    {
        var limite = new string('m', CondicionesContratoAcceso.LongitudMaximaMotivoCupo);
        new CondicionesContratoAcceso(null, null, null, 1, null, limite).MotivoCupo.Should().Be(limite);

        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, null, null, 1, null, limite + "m"))
            .Should().Throw<ArgumentException>().WithParameterName("motivoCupo");
    }

    [Fact]
    public void Un_tipo_o_una_propia_actividad_fuera_del_enum_lanza()
    {
        FluentActions.Invoking(() => new CondicionesContratoAcceso((TipoContratoAcceso)99, null, null, null, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("tipo");
        FluentActions.Invoking(() => new CondicionesContratoAcceso(null, (PropiaActividadContrato)99, null, null, null, null))
            .Should().Throw<ArgumentException>().WithParameterName("propiaActividad");
    }

    // ── Vínculo con el Tenant de la Empresa contratista ─────────────────────────────────────────────────────────────

    [Fact]
    public void VincularTenantContratista_se_escribe_una_sola_vez()
    {
        var contrato = Contrato();
        var tenantContratista = Guid.NewGuid();

        contrato.TenantContratistaId.Should().BeNull("un contrato nace sin vincular");
        contrato.VincularTenantContratista(tenantContratista);
        contrato.TenantContratistaId.Should().Be(tenantContratista);

        FluentActions.Invoking(() => contrato.VincularTenantContratista(Guid.NewGuid()))
            .Should().Throw<InvalidOperationException>("cambiar el vínculo redirigiría la lectura autorizada");
        FluentActions.Invoking(() => contrato.VincularTenantContratista(tenantContratista))
            .Should().Throw<InvalidOperationException>("tampoco se repite con el mismo valor");
        contrato.TenantContratistaId.Should().Be(tenantContratista);
    }

    [Fact]
    public void VincularTenantContratista_rechaza_el_vacio_y_el_propio_Tenant_del_contrato()
    {
        var contrato = Contrato();
        var propio = Guid.NewGuid();
        typeof(CaeManager.Domain.Common.EntidadConTenant)
            .GetProperty(nameof(CaeManager.Domain.Common.EntidadConTenant.TenantId))!.SetValue(contrato, propio);

        FluentActions.Invoking(() => contrato.VincularTenantContratista(Guid.Empty))
            .Should().Throw<ArgumentException>().WithParameterName("tenantContratistaId");
        FluentActions.Invoking(() => contrato.VincularTenantContratista(propio))
            .Should().Throw<ArgumentException>().WithParameterName("tenantContratistaId");
        contrato.TenantContratistaId.Should().BeNull("un vínculo rechazado no toca el contrato");
    }

    // ── Contacto de la Empresa contratista (B-06) ────────────────────────────────────

    [Fact]
    public void Un_contrato_nace_sin_contacto_y_EstablecerContacto_lo_guarda_recortado()
    {
        var contrato = Contrato();
        contrato.ContactoNombre.Should().BeNull("los contratos anteriores a B-06 no tienen contacto");
        contrato.ContactoCorreo.Should().BeNull();

        contrato.EstablecerContacto("  Javier Lacasa Pérez ", " administracion@contratista.example ");

        contrato.ContactoNombre.Should().Be("Javier Lacasa Pérez");
        contrato.ContactoCorreo.Should().Be("administracion@contratista.example");
    }

    [Theory]
    [InlineData("", "a@b.example")]
    [InlineData("   ", "a@b.example")]
    [InlineData("Javier", "")]
    [InlineData("Javier", "  ")]
    public void EstablecerContacto_exige_nombre_y_correo(string nombre, string correo)
    {
        var contrato = Contrato();

        FluentActions.Invoking(() => contrato.EstablecerContacto(nombre, correo)).Should().Throw<ArgumentException>();
        contrato.ContactoNombre.Should().BeNull("un contacto incompleto no deja nada a medias");
        contrato.ContactoCorreo.Should().BeNull();
    }

    [Fact]
    public void EstablecerContacto_rechaza_lo_que_no_cabe_en_la_columna()
    {
        var contrato = Contrato();

        FluentActions.Invoking(() => contrato.EstablecerContacto(new string('a', ContratoAcceso.LongitudMaximaContactoNombre + 1), "a@b.example"))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => contrato.EstablecerContacto("Javier", new string('a', ContratoAcceso.LongitudMaximaContactoCorreo + 1)))
            .Should().Throw<ArgumentException>();
        contrato.EstablecerContacto(new string('a', ContratoAcceso.LongitudMaximaContactoNombre), "a@b.example");
        contrato.ContactoNombre.Should().HaveLength(ContratoAcceso.LongitudMaximaContactoNombre);
    }

    // Revisión Codex 6.3, ronda 1: la misma regla de correo (CorreoDeContacto) que el validador y el handler del alta, con las
    // mismas entradas que ContratoAccesoAutorizacionTests.CorreosNoValidos.
    [Theory]
    [InlineData("ana maria@empresa.example")]
    [InlineData("ana@empresa .example")]
    [InlineData("ana\tmaria@empresa.example")]
    [InlineData("sin-arroba")]
    [InlineData("@empresa.example")]
    [InlineData("ana@")]
    [InlineData("ana@@empresa.example")]
    [InlineData("ana@empresa@example")]
    public void EstablecerContacto_rechaza_un_correo_no_valido_sin_dejar_nada_a_medias(string correo)
    {
        var contrato = Contrato();

        FluentActions.Invoking(() => contrato.EstablecerContacto("Javier", correo))
            .Should().Throw<ArgumentException>().Which.ParamName.Should().Be("correo");
        contrato.ContactoNombre.Should().BeNull("un correo no válido no deja el nombre escrito");
        contrato.ContactoCorreo.Should().BeNull();
    }

    [Fact]
    public void EstablecerContacto_mide_la_longitud_despues_de_recortar()
    {
        const string dominio = "@contratista.example";
        var correoMaximo = new string('a', ContratoAcceso.LongitudMaximaContactoCorreo - dominio.Length) + dominio;
        var contrato = Contrato();

        contrato.EstablecerContacto("  " + new string('a', ContratoAcceso.LongitudMaximaContactoNombre) + " ", " " + correoMaximo + "  ");

        contrato.ContactoNombre.Should().HaveLength(ContratoAcceso.LongitudMaximaContactoNombre);
        contrato.ContactoCorreo.Should().Be(correoMaximo);
        FluentActions.Invoking(() => Contrato().EstablecerContacto("Javier", " a" + correoMaximo + " "))
            .Should().Throw<ArgumentException>("recortado, el correo no cabe en la columna");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Finalizado)]
    [InlineData(EstadoContratoAcceso.Cancelado)]
    [InlineData(EstadoContratoAcceso.Rechazado)]
    public void EstablecerContacto_solo_en_un_contrato_abierto(EstadoContratoAcceso estado)
    {
        var contrato = EnEstado(estado);

        FluentActions.Invoking(() => contrato.EstablecerContacto("Javier", "a@b.example")).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void El_contacto_y_las_notas_no_llegan_en_claro_al_historial_de_auditoria()
    {
        IPropiedadesSensiblesAuditoria contrato = Contrato();

        contrato.PropiedadesSensiblesAuditoria.Should().BeEquivalentTo(
            nameof(ContratoAcceso.ContactoNombre), nameof(ContratoAcceso.ContactoCorreo), nameof(ContratoAcceso.Notas),
            nameof(ContratoAcceso.HuellaAlta));
    }

    /// <summary>La expresión que traducen las consultas y el método en memoria son el mismo criterio.</summary>
    private static void CoincideConLaExpresion(ContratoAcceso contrato, DateOnly fecha) =>
        ContratoAcceso.EstaVigenteEn(fecha).Compile()(contrato).Should().Be(contrato.VigenteEn(fecha),
            "EstaVigenteEn y VigenteEn tienen que decir lo mismo el {0}", fecha);
}
