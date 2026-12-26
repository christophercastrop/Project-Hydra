using CaeManager.Application.AsistenteIa;
using CaeManager.Application.AsistenteIa.Candidatos;
using CaeManager.Application.AsistenteIa.Decisiones;
using CaeManager.Application.AsistenteIa.Ordenes;
using CaeManager.Application.AsistenteIa.Queries.ProponerPlan;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Domain.AsistenteIa;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Options;
using Q = CaeManager.Application.AsistenteIa.Candidatos.ObtenerCandidatosAsistenteQueryHandler;

namespace CaeManager.Application.Tests.AsistenteIa;

/// <summary>
/// Orquestación del plan propuesto: Nivel 0 sobre toda la cartera antes de enviar el texto,
/// candidatos solo de la cartera, Tenant destino y datos pendientes. La regla del
/// Tenant y el sellado tienen su propia suite (<see cref="CandidatosAsistenteTests"/>).
/// </summary>
public class ProponerPlanAsistenteQueryHandlerTests
{
    private static readonly Guid TenantA = Guid.NewGuid();
    private static readonly Guid TenantB = Guid.NewGuid();
    private static readonly Guid CentroA = Guid.NewGuid();
    private static readonly Guid CentroB = Guid.NewGuid();
    private static readonly Guid TrabajadorA = Guid.NewGuid();
    private static readonly Guid TrabajadorB = Guid.NewGuid();

    private const string Orden = "Visita de Ana Ruiz a Nave Norte el 5 de octubre";

    [Fact]
    public async Task La_propuesta_consume_cuota_por_Tenant_y_la_siguiente_se_rechaza_sin_llamar_al_proveedor()
    {
        var opciones = Options.Create(new AsistenteConsultaOptions { MaxPropuestasTenant = 1 });
        var limitador = new LimitadorConsultaIa(opciones, TimeProvider.System);
        var decisiones = new DecisionesFalsas(ordenId: null);

        var primera = await Handler(decisiones, limitador: limitador).Handle(new(Orden), default);
        var segunda = await Handler(decisiones, limitador: limitador).Handle(new(Orden), default);
        var otroTenant = await Handler(decisiones, pantalla: TenantB, limitador: limitador).Handle(new(Orden), default);

        primera.EsExitoso.Should().BeTrue();
        segunda.EsFallido.Should().BeTrue();
        segunda.Error.Codigo.Should().Be("AsistenteIa.CuotaTenant");
        segunda.Error.Mensaje.Should().Be(TextosConsulta.Obtener("CuotaTenant"));
        otroTenant.EsExitoso.Should().BeTrue();
        decisiones.Clasificaciones.Should().Be(2);
    }

    [Fact]
    public async Task Una_propuesta_que_llama_dos_veces_al_proveedor_consume_una_sola_reserva()
    {
        var limitador = new LimitadorConsultaIa(
            Options.Create(new AsistenteConsultaOptions { MaxPropuestasTenant = 2 }), TimeProvider.System);
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro,
            new SeleccionCandidatoDto(Q.CampoCentro, CentroA, 92));

        var primera = await Handler(decisiones, limitador: limitador).Handle(new(Orden), default);
        decisiones.Solicitadas.Should().NotBeNull("la primera propuesta clasifica y además selecciona candidatos");
        var segunda = await Handler(decisiones, limitador: limitador).Handle(new(Orden), default);
        var tercera = await Handler(decisiones, limitador: limitador).Handle(new(Orden), default);

        primera.EsExitoso.Should().BeTrue();
        segunda.EsExitoso.Should().BeTrue();
        tercera.Error.Codigo.Should().Be("AsistenteIa.CuotaTenant");
        decisiones.Clasificaciones.Should().Be(2);
    }

    [Fact]
    public async Task La_cuota_de_propuestas_se_libera_al_pasar_la_ventana()
    {
        var reloj = new RelojFalso();
        var limitador = new LimitadorConsultaIa(Options.Create(new AsistenteConsultaOptions
        {
            MaxPropuestasTenant = 1,
            VentanaCuota = TimeSpan.FromMinutes(10),
        }), reloj);
        var decisiones = new DecisionesFalsas(ordenId: null);

        (await Handler(decisiones, limitador: limitador).Handle(new(Orden), default)).EsExitoso.Should().BeTrue();
        reloj.Avanzar(TimeSpan.FromMinutes(9));
        (await Handler(decisiones, limitador: limitador).Handle(new(Orden), default)).EsFallido.Should().BeTrue();
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await Handler(decisiones, limitador: limitador).Handle(new(Orden), default)).EsExitoso.Should().BeTrue();

        decisiones.Clasificaciones.Should().Be(2);
    }

    [Fact]
    public void La_cuota_de_propuestas_esta_separada_de_la_de_la_Consulta()
    {
        var limitador = new LimitadorConsultaIa(Options.Create(new AsistenteConsultaOptions
        {
            MaxPreguntasTenant = 1,
            MaxPropuestasTenant = 1,
        }), TimeProvider.System);

        limitador.IntentarReservarPropuesta(TenantA).Should().BeNull();
        limitador.IntentarReservar(Guid.NewGuid(), TenantA).Should().BeNull("la propuesta no gasta la cuota de la Consulta");
        limitador.IntentarReservarPropuesta(TenantA)!.Codigo.Should().Be("AsistenteIa.CuotaTenant");
        limitador.IntentarReservar(Guid.NewGuid(), TenantA)!.Codigo.Should().Be("AsistenteIa.CuotaTenant");
    }

    [Fact]
    public async Task Un_rechazo_por_instruccion_o_por_cartera_no_gasta_cuota()
    {
        LimitadorConsultaIa Limitador() => new(
            Options.Create(new AsistenteConsultaOptions { MaxPropuestasTenant = 1 }), TimeProvider.System);
        var sinInstruccionEnPantalla = Limitador();
        var carteraIncompleta = Limitador();
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro);

        var pantalla = await Handler(decisiones, habilitados: [TenantB], limitador: sinInstruccionEnPantalla)
            .Handle(new(Orden), default);
        var cartera = await Handler(decisiones, mediator: new MediatorFalso(DosTenants(), habilitados: [TenantA]),
            limitador: carteraIncompleta).Handle(new(Orden), default);

        pantalla.Error.Codigo.Should().Be("AsistenteIa.SinInstruccion");
        cartera.EsFallido.Should().BeTrue();
        decisiones.Clasificaciones.Should().Be(0);
        sinInstruccionEnPantalla.IntentarReservarPropuesta(TenantA).Should().BeNull("la cuota se reserva después de comprobar la instrucción");
        carteraIncompleta.IntentarReservarPropuesta(TenantA).Should().BeNull("la cuota se reserva después de comprobar la cartera");
    }

    [Fact]
    public async Task Las_reservas_de_propuesta_concurrentes_no_superan_el_limite()
    {
        var limitador = new LimitadorConsultaIa(
            Options.Create(new AsistenteConsultaOptions { MaxPropuestasTenant = 10 }), TimeProvider.System);

        var resultados = await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(_ => Task.Run(() => limitador.IntentarReservarPropuesta(TenantA))));

        resultados.Count(r => r is null).Should().Be(10);
    }

    [Fact]
    public async Task Sin_Tenant_efectivo_no_se_reserva_cuota_ni_se_llama_al_proveedor()
    {
        var limitador = new LimitadorConsultaIa(
            Options.Create(new AsistenteConsultaOptions { MaxPropuestasTenant = 1 }), TimeProvider.System);
        var decisiones = new DecisionesFalsas(ordenId: null);

        var vacio = await Handler(decisiones, pantalla: Guid.Empty, habilitados: [Guid.Empty, TenantA, TenantB], limitador: limitador)
            .Handle(new(Orden), default);

        vacio.Error.Codigo.Should().Be("AsistenteIa.SinInstruccion");
        decisiones.Clasificaciones.Should().Be(0);
        limitador.IntentarReservarPropuesta(Guid.Empty).Should().BeNull("el rechazo no consumió ninguna reserva");
    }

    [Fact]
    public async Task Sin_instruccion_en_el_Tenant_de_la_pantalla_no_se_llama_al_proveedor()
    {
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro);

        var resultado = await Handler(decisiones, habilitados: [TenantB]).Handle(new(Orden), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("AsistenteIa.SinInstruccion");
        resultado.Error.Mensaje.Should().StartWith("Esta organización todavía no tiene").And.NotContainEquivalentOf("tenant");
        decisiones.Clasificaciones.Should().Be(0);
        decisiones.Solicitadas.Should().BeNull();

        var porObjecion = await Handler(decisiones, excluidosPorObjecion: [TenantA]).Handle(new(Orden), default);
        porObjecion.Error.Codigo.Should().Be("AsistenteIa.SinInstruccion");
        porObjecion.Error.Mensaje.Should().Contain("al objetar a un subencargado", "#2010, D-7: con la instrucción vigente, la causa es la objeción")
            .And.NotContain("todavía no tiene");
        decisiones.Clasificaciones.Should().Be(0);
    }

    [Fact]
    public async Task Si_el_modelo_se_abstiene_no_hay_plan_ni_se_leen_candidatos()
    {
        var decisiones = new DecisionesFalsas(ordenId: null);
        var mediator = new MediatorFalso(DosTenants());

        var resultado = await Handler(decisiones, mediator: mediator).Handle(new(Orden), default);

        resultado.Valor.Situacion.Should().Be(SituacionPlan.NoEntendido);
        resultado.Valor.Confirmable.Should().BeFalse();
        mediator.Consultas.Should().Be(0);
        decisiones.Solicitadas.Should().BeNull();
    }

    [Fact]
    public async Task Una_visita_con_datos_de_un_Tenant_propone_ese_Tenant_y_deja_las_fechas_pendientes()
    {
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro,
            new(Q.CampoCentro, CentroA, 92), new(Q.CampoTrabajadores, TrabajadorA, 88));

        var plan = (await Handler(decisiones, pantalla: TenantB).Handle(new(Orden), default)).Valor;

        plan.Situacion.Should().Be(SituacionPlan.Propuesto);
        plan.OrdenId.Should().Be(CatalogoOrdenesAsistente.VisitaPuntualACentro);
        plan.Destino!.Situacion.Should().Be(SituacionTenantDestino.Unico);
        plan.Destino.Tenant!.TenantId.Should().Be(TenantA);
        plan.Destino.DistintoDePantalla.Should().BeTrue();

        var centro = plan.Datos.Single(d => d.Campo == Q.CampoCentro);
        centro.CandidatoId.Should().Be(CentroA);
        centro.Nombre.Should().Be("Nave Norte · en Tenant A");
        centro.TenantId.Should().Be(TenantA);
        centro.Confianza.Should().Be(92);

        plan.Datos.Single(d => d.Campo == "fecha_inicio").Pendiente.Should().NotBeNull();
        plan.Confirmable.Should().BeFalse("las fechas obligatorias todavía no se resuelven");
    }

    [Fact]
    public async Task Un_Tenant_de_la_cartera_sin_instruccion_falla_cerrado_sin_enviar_el_texto_al_proveedor()
    {
        // El texto puede nombrar a Ana Ruiz de Tenant B aunque la pantalla sea la
        // de A: no hay forma de filtrarlo en local, así que no sale nada.
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro);
        var mediator = new MediatorFalso(DosTenants(), habilitados: [TenantA]);

        var resultado = await Handler(decisiones, habilitados: [TenantA], mediator: mediator).Handle(new(Orden), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(InstruccionIaCarteraDto.CodigoError);
        resultado.Error.Mensaje.Should().Contain("Tenant B").And.NotContain("Tenant A");
        decisiones.Clasificaciones.Should().Be(0);
        decisiones.Solicitadas.Should().BeNull();
        mediator.Consultas.Should().Be(0, "ni siquiera se leen candidatos");
    }

    [Fact]
    public async Task Un_Tenant_que_aparece_en_los_candidatos_sin_haberse_comprobado_falla_cerrado()
    {
        // La cartera cambió entre la comprobación y la lectura de candidatos: B no
        // se comprobó, así que sus candidatos no viajan.
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro);
        var mediator = new MediatorFalso(DosTenants(), comprobados: [new(TenantA, "Tenant A", true)]);

        var resultado = await Handler(decisiones, mediator: mediator).Handle(new(Orden), default);

        resultado.Error.Codigo.Should().Be(InstruccionIaCarteraDto.CodigoError);
        resultado.Error.Mensaje.Should().Contain("Tenant B").And.NotContain("No se ha enviado",
            "el texto ya salió para clasificar la orden: el mensaje no puede negarlo");
        decisiones.Solicitadas.Should().BeNull();
    }

    [Fact]
    public async Task Se_pregunta_por_el_Tenant_aunque_la_orden_del_catalogo_no_lo_declare()
    {
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro);

        await Handler(decisiones).Handle(new(Orden), default);

        CatalogoOrdenesAsistente.PorId(CatalogoOrdenesAsistente.VisitaPuntualACentro)!.Campos
            .Should().NotContain(c => c.Nombre == Q.CampoTenant);
        decisiones.Solicitadas!.Select(s => s.Campo.Nombre).Should().Contain(Q.CampoTenant);
    }

    [Fact]
    public async Task Un_Tenant_elegido_fuera_de_la_cartera_se_rechaza_sin_llamar_al_proveedor_para_seleccionar()
    {
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro);

        var resultado = await Handler(decisiones).Handle(new(Orden, TenantElegido: Guid.NewGuid()), default);

        resultado.Error.Codigo.Should().Be("AsistenteIa.TenantFueraDeCartera");
        resultado.Error.Mensaje.Should().Be("La organización elegida no es de tu cartera.",
            "es una denegación: no lleva el nombre de una organización que no es de la cartera, solo «la organización»");
        decisiones.Solicitadas.Should().BeNull();
    }

    [Fact]
    public async Task Una_mezcla_de_Tenants_llega_al_plan_y_no_es_confirmable()
    {
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro,
            new(Q.CampoCentro, CentroA, 92), new(Q.CampoTrabajadores, TrabajadorB, 88));

        var plan = (await Handler(decisiones).Handle(new(Orden), default)).Valor;

        plan.Destino!.Situacion.Should().Be(SituacionTenantDestino.Mezcla);
        plan.Confirmable.Should().BeFalse();
    }

    [Fact]
    public async Task Un_candidato_que_no_estaba_en_la_lista_no_entra_en_el_plan()
    {
        // El contrato del servicio lo prohíbe; si una implementación lo incumple,
        // el dato queda sin resolver en vez de reventar o colarse en el plan.
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro,
            new SeleccionCandidatoDto(Q.CampoCentro, Guid.NewGuid(), 97));

        var plan = (await Handler(decisiones).Handle(new(Orden), default)).Valor;

        var centro = plan.Datos.Single(d => d.Campo == Q.CampoCentro);
        centro.CandidatoId.Should().BeNull();
        centro.TenantId.Should().BeNull();
        centro.Confianza.Should().Be(0);
    }

    [Theory]
    [InlineData(255, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task La_visita_resuelve_el_Centro_y_reserva_los_Trabajadores_para_seleccion_manual(
        int cantidad, bool conTelefono)
    {
        var cartera = DosTenants();
        string Nombre(int i) => conTelefono
            ? i == 1 ? "Persona 900 000 000" : "Persona (900) 000 000"
            : cantidad == 2 ? "Persona" : $"Persona {i}";
        var trabajadores = Enumerable.Range(1, cantidad)
            .Select(i => new CandidatoSelladoDto(Guid.NewGuid(), Nombre(i), TenantB))
            .ToList();
        var porCampo = cartera.PorCampo.ToDictionary(p => p.Key, p => p.Value);
        porCampo[Q.CampoTrabajadores] = trabajadores;
        var mediator = new MediatorFalso(cartera with { PorCampo = porCampo });
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro,
            new(Q.CampoCentro, CentroA, 92), new(Q.CampoTrabajadores, trabajadores[0].Id, 88));

        var plan = (await Handler(decisiones, mediator: mediator).Handle(new(Orden), default)).Valor;

        decisiones.Solicitadas!.Select(s => s.Campo.Nombre).Should().BeEquivalentTo(new[] { Q.CampoCentro, Q.CampoTenant });
        plan.Situacion.Should().Be(SituacionPlan.Propuesto);
        plan.Destino!.Tenant!.TenantId.Should().Be(TenantA);
        plan.Datos.Single(d => d.Campo == Q.CampoCentro).CandidatoId.Should().Be(CentroA);
        var dato = plan.Datos.Single(d => d.Campo == Q.CampoTrabajadores);
        dato.Completo.Should().BeFalse();
        dato.Confianza.Should().Be(0);
        dato.Pendiente.Should().Contain("No hemos podido buscar");
        plan.Avisos.Should().ContainSingle().Which.Should().Match<AvisoPasoTareaAsistente>(a =>
            a.Gravedad == GravedadAvisoPasoTareaAsistente.Advertencia && a.Campo == Q.CampoTrabajadores
            && a.Texto.Contains("trabajadores") && a.Texto.Contains("Comprueba que la organización"));
        PlanDecisionCerrada.ParaSeleccionar(Orden, decisiones.Solicitadas!).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_dato_que_situa_el_Tenant_no_se_pregunta_el_plan_de_la_pantalla_lo_avisa()
    {
        var cartera = DosTenants();
        var porCampo = cartera.PorCampo.ToDictionary(p => p.Key, p => p.Value);
        porCampo[Q.CampoCentro] = [new(CentroA, "Nave igual", TenantA), new(Guid.NewGuid(), "Nave igual", TenantB)];
        var mediator = new MediatorFalso(cartera with { PorCampo = porCampo });

        var plan = (await Handler(new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro), mediator: mediator)
            .Handle(new(Orden), default)).Valor;

        plan.Destino!.Tenant!.TenantId.Should().Be(TenantA, "nada sitúa otro Tenant y queda el de la pantalla");
        plan.Avisos.Should().Contain(a => a.Campo == Q.CampoCentro && a.Texto.Contains("Comprueba que la organización"));
    }

    [Fact]
    public async Task Con_una_sola_organizacion_el_plan_sigue_y_el_aviso_no_la_menciona()
    {
        var cartera = DosTenants();
        var porCampo = cartera.PorCampo.ToDictionary(
            p => p.Key, p => (IReadOnlyList<CandidatoSelladoDto>)p.Value.Where(c => c.TenantId == TenantA).ToList());
        porCampo[Q.CampoCentro] = [new(CentroA, "Nave igual", TenantA), new(Guid.NewGuid(), "Nave igual", TenantA)];
        var mediator = new MediatorFalso(cartera with
        {
            Tenants = cartera.Tenants.Where(t => t.TenantId == TenantA).ToList(),
            PorCampo = porCampo,
        });

        var plan = (await Handler(new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro), mediator: mediator)
            .Handle(new(Orden), default)).Valor;

        plan.Destino!.Tenant!.TenantId.Should().Be(TenantA);
        plan.Avisos.Should().ContainSingle().Which.Texto.Should().NotContain("organización");
    }

    [Fact]
    public async Task Una_abstencion_no_se_confunde_con_un_dato_sin_preguntar()
    {
        var plan = (await Handler(new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro))
            .Handle(new(Orden), default)).Valor;

        plan.Avisos.Should().BeNullOrEmpty();
        plan.Datos.Single(d => d.Campo == Q.CampoCentro).Pendiente.Should().NotContain("No hemos podido buscar");
    }

    [Fact]
    public async Task Sin_poder_preguntar_por_el_Tenant_no_hay_plan_salvo_que_se_elija_a_mano()
    {
        var cartera = DosTenants();
        var porCampo = cartera.PorCampo.ToDictionary(p => p.Key, p => p.Value);
        porCampo[Q.CampoTenant] = [new(TenantA, "Tenant igual", TenantA), new(TenantB, "Tenant igual", TenantB)];
        var mediator = new MediatorFalso(cartera with { PorCampo = porCampo });
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro, new SeleccionCandidatoDto(Q.CampoCentro, CentroA, 92));

        var sinElegir = await Handler(decisiones, mediator: mediator).Handle(new(Orden), default);
        decisiones.Solicitadas.Should().BeNull("no se envía nada más al proveedor");
        var elegido = await Handler(decisiones, mediator: mediator).Handle(new(Orden, TenantB), default);

        sinElegir.Error.Codigo.Should().Be("AsistenteIa.TenantSinDistinguir");
        elegido.Valor.Destino!.Situacion.Should().Be(SituacionTenantDestino.Discrepancia, "el Centro sigue siendo de otro Tenant");
    }

    [Fact]
    public async Task Un_fallo_del_proveedor_al_seleccionar_se_propaga()
    {
        var error = Error.Crear("AsistenteIa.Proveedor", "caído");
        var decisiones = new DecisionesFalsas(CatalogoOrdenesAsistente.VisitaPuntualACentro) { FalloSeleccion = error };

        var resultado = await Handler(decisiones).Handle(new(Orden), default);

        resultado.Error.Should().Be(error);
    }

    [Fact]
    public void Confirmable_exige_Tenant_unico_orden_ejecutable_y_todos_los_obligatorios()
    {
        var unico = new TenantDestinoDto(SituacionTenantDestino.Unico, new(TenantA, "Tenant A", true), [], "");
        var elegir = unico with { Situacion = SituacionTenantDestino.Elegir, Tenant = null };
        DatoPropuestoDto Dato(bool obligatorio, Guid? id) => new("c", "", obligatorio, id, null, null, 0, null);
        PlanPropuestoDto Plan(TenantDestinoDto destino, bool ejecutable, params DatoPropuestoDto[] datos) =>
            new(SituacionPlan.Propuesto, "x", 90, datos, destino, ejecutable, null);

        Plan(unico, true, Dato(true, Guid.NewGuid()), Dato(false, null)).Confirmable.Should().BeTrue();
        Plan(unico, true, Dato(true, null)).Confirmable.Should().BeFalse();
        Plan(unico, false, Dato(true, Guid.NewGuid())).Confirmable.Should().BeFalse();
        Plan(elegir, true, Dato(true, Guid.NewGuid())).Confirmable.Should().BeFalse();
    }

    private static ProponerPlanAsistenteQueryHandler Handler(
        DecisionesFalsas decisiones, Guid? pantalla = null, Guid[]? habilitados = null, MediatorFalso? mediator = null,
        LimitadorConsultaIa? limitador = null, Guid[]? excluidosPorObjecion = null) =>
        new(mediator ?? new MediatorFalso(DosTenants(), habilitados), decisiones,
            new InstruccionPorTenant(habilitados ?? [TenantA, TenantB], excluidosPorObjecion ?? []), new TenantActualFalso(pantalla ?? TenantA),
            limitador ?? new LimitadorConsultaIa(Options.Create(new AsistenteConsultaOptions()), TimeProvider.System));

    private static CandidatosAsistenteDto DosTenants() => new(
        [new(TenantA, "Tenant A", true), new(TenantB, "Tenant B", false)],
        new Dictionary<string, IReadOnlyList<CandidatoSelladoDto>>
        {
            [Q.CampoTenant] = [new(TenantA, "Tenant A", TenantA), new(TenantB, "Tenant B", TenantB)],
            [Q.CampoCentro] = [new(CentroA, "Nave Norte · en Tenant A", TenantA), new(CentroB, "Nave Norte · en Tenant B", TenantB)],
            [Q.CampoTrabajadores] = [new(TrabajadorA, "Ana Ruiz · en Tenant A", TenantA), new(TrabajadorB, "Ana Ruiz · en Tenant B", TenantB)],
        });

    private sealed class DecisionesFalsas(string? ordenId, params SeleccionCandidatoDto[] selecciones)
        : IDecisionesCerradasAsistenteService
    {
        public int Clasificaciones { get; private set; }
        public IReadOnlyList<SeleccionSolicitadaDto>? Solicitadas { get; private set; }
        public Error? FalloSeleccion { get; init; }

        public Task<Result<ClasificacionOrdenDto>> ClasificarOrdenAsync(string textoOrden, CancellationToken cancellationToken = default)
        {
            Clasificaciones++;
            return Task.FromResult(Result.Exito(new ClasificacionOrdenDto(ordenId, 90)));
        }

        public Task<Result<IReadOnlyList<SeleccionCandidatoDto>>> SeleccionarCandidatosAsync(
            string textoOrden, IReadOnlyList<SeleccionSolicitadaDto> solicitadas, CancellationToken cancellationToken = default)
        {
            Solicitadas = solicitadas;
            return Task.FromResult(FalloSeleccion is { } error
                ? Result.Fallo<IReadOnlyList<SeleccionCandidatoDto>>(error)
                : Result.Exito<IReadOnlyList<SeleccionCandidatoDto>>(selecciones));
        }
    }

    private sealed class RelojFalso : TimeProvider
    {
        private DateTimeOffset _ahora = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _ahora;
        public void Avanzar(TimeSpan tiempo) => _ahora += tiempo;
    }

    /// <summary>
    /// <paramref name="habilitados"/> tienen instrucción vigente; de ellos, <paramref name="excluidosPorObjecion"/> tienen
    /// la IA apagada por su objeción a un subencargado (#2010, D-7).
    /// </summary>
    private sealed class InstruccionPorTenant(Guid[] habilitados, Guid[] excluidosPorObjecion) : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(habilitados.Contains(tenantId) && !excluidosPorObjecion.Contains(tenantId));

        public Task<bool> TieneInstruccionVigenteAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(habilitados.Contains(tenantId));
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    /// <summary>
    /// Resuelve la lectura de candidatos y la comprobación de la cartera. Sin
    /// <paramref name="comprobados"/>, la cartera comprobada es la misma que la de
    /// los candidatos, repartida según <paramref name="habilitados"/>.
    /// </summary>
    private sealed class MediatorFalso(
        CandidatosAsistenteDto candidatos, Guid[]? habilitados = null, TenantDeCarteraDto[]? comprobados = null) : IMediator
    {
        public int Consultas { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ComprobarInstruccionIaCarteraQuery)
            {
                var cartera = comprobados is not null
                    ? new InstruccionIaCarteraDto(comprobados, [])
                    : new InstruccionIaCarteraDto(
                        candidatos.Tenants.Where(t => (habilitados ?? [TenantA, TenantB]).Contains(t.TenantId)).ToList(),
                        candidatos.Tenants.Where(t => !(habilitados ?? [TenantA, TenantB]).Contains(t.TenantId)).ToList());
                return Task.FromResult((TResponse)(object)cartera);
            }
            if (request is not ObtenerCandidatosAsistenteQuery)
                throw new NotSupportedException(request.GetType().Name);
            Consultas++;
            return Task.FromResult((TResponse)(object)candidatos);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
