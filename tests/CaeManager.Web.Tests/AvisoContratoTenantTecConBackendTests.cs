using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El aviso de contrato nuevo con datos reales (B-09b): el adaptador traduce la Query sin inventar lo que la lectura
/// vinculada no da, trata una lectura denegada como «sin avisos», Confirmar va a <see cref="DecidirTenantTceCommand"/> (nunca a
/// un contrato concreto) y no hay camino a Rechazar, y el diálogo recorre solo los pares con pendientes.
/// </summary>
public sealed class AvisoContratoTenantTecConBackendTests : BunitContext
{
    private static readonly Guid Tce = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid OtroTce = Guid.Parse("66666666-6666-6666-6666-666666666666");

    public AvisoContratoTenantTecConBackendTests()
    {
        // Sin ninguna ventana por delante, el aviso de contrato sale en cuanto llega su lectura.
        Services.AddScoped(_ => new CaeManager.Web.Features.Cumplimiento.VentanasObligatorias(null!));
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
    }

    private AvisoContratoTenantTecConBackend Adaptador(MediatorFalso mediador, bool participanteTec = true) =>
        new(mediador, new PuertaTec(participanteTec), Puerta, Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

    private readonly PuertaAccesoDatos Puerta = new();

    private sealed class PuertaTec(bool participanteTec) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(participanteTec && capacidad == CapacidadInbound.ParticipanteTec);
    }

    private static AvisoContratoNuevoDto Dto(Guid tce, string? nombre, params ContratoAvisoDto[] contratos) =>
        new(tce, nombre, contratos, TienePendientes: contratos.Any(c => c.PendienteDeConfirmar));

    private static ContratoAvisoDto Contrato(Guid centro, string? centroNombre, DateOnly inicio, DateOnly? fin, bool pendiente = true) =>
        new(Guid.NewGuid(), centro, centroNombre, inicio, fin, pendiente);

    // ---- Adaptador ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pendientes_traduce_el_par_con_sus_Centros_y_su_vigencia_sin_inventar_lo_que_no_da_la_lectura()
    {
        var planta = Guid.NewGuid();
        var mediador = new MediatorFalso
        {
            Avisos =
            [
                Dto(Tce, "Logística Delta Sur S.A.",
                    Contrato(planta, "Planta Norte", new DateOnly(2026, 12, 1), new DateOnly(2027, 5, 31)),
                    Contrato(planta, "Planta Norte", new DateOnly(2027, 1, 1), new DateOnly(2027, 11, 30)),
                    Contrato(Guid.NewGuid(), null, new DateOnly(2027, 2, 1), new DateOnly(2027, 3, 1))),
                Dto(OtroTce, null, Contrato(Guid.NewGuid(), "Almacén Sur", new DateOnly(2026, 12, 15), null)),
            ],
        };

        var avisos = await Adaptador(mediador).PendientesAsync();

        avisos.Should().HaveCount(2);
        var delta = avisos[0];
        (delta.ClienteEmpresarialId, delta.Cliente, delta.Iniciales, delta.Contratos)
            .Should().Be((Tce, "Logística Delta Sur S.A.", "LD", 3));
        delta.Vigencia.Should().Be("01/12/2026 – 30/11/2027");
        delta.Centros.Select(c => c.Nombre).Should().Equal(["Planta Norte"], "un Centro sin nombre no se inventa y no se repite");
        delta.Centros[0].PendienteDeConfirmar.Should().BeNull("con un solo estado el aviso sigue agrupando por Centro");
        delta.Centros[0].Vigencia.Should().BeNull();
        (delta.Fecha, delta.Por, delta.Tipo, delta.Actividades, delta.Entran, delta.DocumentosAportados, delta.DocumentosPedidos)
            .Should().Be(((DateOnly?)null, (string?)null, (string?)null, (string?)null, (string?)null, (int?)null, (int?)null));
        delta.Centros[0].Should().BeEquivalentTo(new { Direccion = (string?)null, Cupo = (int?)null, Requisitos = (int?)null });

        avisos[1].Cliente.Should().NotBeNullOrWhiteSpace("un Tenant TCE sin razón social única sale con el texto neutro");
        avisos[1].Vigencia.Should().Be("Desde el 15/12/2026");
    }

    [Fact]
    public async Task Sin_ParticipanteTec_no_pregunta_a_la_Query_y_devuelve_sin_avisos()
    {
        // El Inicio monta el aviso para todos los usuarios: quien no es Administrador del lado TEC no debe provocar un fallo
        // SinCapacidad por carga (LoggingBehavior lo cuenta en la ventana de salud operativa).
        var mediador = new MediatorFalso { Avisos = [Dto(Tce, "Logística Delta Sur S.A.", Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null))] };

        (await Adaptador(mediador, participanteTec: false).PendientesAsync()).Should().BeEmpty();
        mediador.Lecturas.Should().Be(0, "sin la capacidad ni se pregunta");

        (await Adaptador(mediador).PendientesAsync()).Should().ContainSingle("control positivo: con la capacidad sí se pregunta");
        mediador.Lecturas.Should().Be(1);
    }

    [Fact]
    public async Task La_comprobacion_de_la_capacidad_va_por_la_PuertaAccesoDatos()
    {
        // La capacidad lee de la base fuera de MediatR (el rol por operación): sin la puerta chocaría con las Queries del Inicio.
        var puertaDelCircuito = new PuertaAccesoDatos();
        var sonda = new PuertaQueSondea(puertaDelCircuito);
        var adaptador = new AvisoContratoTenantTecConBackend(new MediatorFalso(), sonda, puertaDelCircuito,
            Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

        await adaptador.PendientesAsync();

        sonda.Llamadas.Should().Be(1);
        sonda.OtroFlujoEntroMientrasTanto.Should().BeFalse("quien comprueba la capacidad tiene la puerta: otro flujo espera a que salga");
    }

    private sealed class PuertaQueSondea(PuertaAccesoDatos puerta) : IAutorizacionInbound
    {
        public int Llamadas { get; private set; }
        public bool OtroFlujoEntroMientrasTanto { get; private set; }

        public async Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Llamadas++;
            // Otro flujo de verdad: sin heredar la marca de reentrada de la puerta, que viaja en el contexto de ejecución.
            Task otro;
            using (ExecutionContext.SuppressFlow())
                otro = Task.Run(() => puerta.EjecutarAsync(() => Task.CompletedTask), cancellationToken);
            await Task.Delay(150, cancellationToken);
            OtroFlujoEntroMientrasTanto = otro.IsCompleted;
            return true;
        }
    }
    [Fact]
    public void El_aviso_se_registra_como_componente_del_Inicio_de_Inbound()
    {
        var servicios = new ServiceCollection();

        InboundServicios.Registrar(servicios);

        servicios.Where(d => d.ServiceType == typeof(ComponenteDeInicio)).Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Should().ContainSingle(c => c.Componente == typeof(AvisoContratoNuevoAlInicio));
    }

    [Theory]
    [MemberData(nameof(LecturasDenegadas))]
    public async Task Una_lectura_denegada_es_sin_avisos_y_no_un_error(string codigo)
    {
        var mediador = new MediatorFalso { Lectura = Result.Fallo<IReadOnlyList<AvisoContratoNuevoDto>>(Error.Crear(codigo, "no")) };

        (await Adaptador(mediador).PendientesAsync()).Should().BeEmpty();
    }

    public static TheoryData<string> LecturasDenegadas() => new()
    {
        // Las dos denegaciones que la Query responde como fallo (las de la autoridad del par son una lista vacía):
        // un Tenant sin ParticipanteTec…
        AutorizacionInboundErrores.SinCapacidad.Codigo,
        // …y el encargo no pleno, que ExclusionesDelEncargoBehavior corta antes del handler.
        ErroresEncargoAdministracion.ActoExcluido.Codigo,
    };

    [Fact]
    public async Task Confirmar_decide_el_par_con_el_Command_real_y_no_hay_camino_a_rechazarlo()
    {
        var mediador = new MediatorFalso();

        (await Adaptador(mediador).ConfirmarAsync(Tce)).Should().Be(ResultadoAccionTec.Hecho);

        mediador.Enviados.Should().Equal(new DecidirTenantTceCommand(Tce, true));
        mediador.Enviados.Should().NotContain(e => e is DecidirContratoAccesoTecCommand, "el rechazo de un contrato concreto es final");
        typeof(IAvisoContratoTenantTec).GetMethods().Select(m => m.Name).Should().NotContain(n => n.Contains("Rechazar"),
            "el rechazo del par no se ofrece mientras la UI no lo pueda deshacer");
    }

    [Theory]
    [MemberData(nameof(Denegaciones))]
    public async Task Una_denegacion_del_Command_no_se_da_por_hecha(string codigo)
    {
        var mediador = new MediatorFalso { Resultado = Result.Fallo<DecisionTenantTceDto>(Error.Crear(codigo, "no")) };

        (await Adaptador(mediador).ConfirmarAsync(Tce)).Should().Be(ResultadoAccionTec.Error);
    }

    public static TheoryData<string> Denegaciones() => new()
    {
        // B9-2: el Administrador de un Operador CAE externo, con encargo pleno incluido.
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
        // Un contrato o par ya decidido: otro Administrador respondió antes.
        DecisionesTenantTecErrores.YaDecidido.Codigo,
        // Otro Tenant TEC, o un Tenant TCE sin contratos con este.
        ConsentimientoLecturaErrores.SinContratoVinculado.Codigo,
    };

    // ---- Componente ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("es-ES", "Activo", "Pendiente de aceptar", "Centro sin nombre disponible")]
    [InlineData("ca-ES", "Actiu", "Pendent d'acceptar", "Centre sense nom disponible")]
    public void El_aviso_mixto_distingue_cada_contrato_aunque_compartan_Centro_o_falte_su_nombre(
        string idioma, string activo, string pendiente, string sinNombre)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            var planta = Guid.NewGuid();
            var inicio = new DateOnly(2026, 12, 1);
            var mediador = new MediatorFalso
            {
                Avisos = [Dto(Tce, "Logística Delta Sur",
                    Contrato(planta, "Planta Norte", inicio, null, pendiente: false),
                    Contrato(planta, "Planta Norte", inicio.AddDays(1), null),
                    Contrato(Guid.NewGuid(), null, inicio.AddDays(2), null))],
            };
            Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));

            var filas = Render<AvisoContratoNuevoAlInicio>().FindAll("[role=dialog] section");

            filas.Select(f => f.QuerySelector("h3")!.TextContent).Should().Equal(["Planta Norte", "Planta Norte", sinNombre]);
            filas.Select(f => f.QuerySelector("[data-pieza=pastilla]")!.TextContent.Trim()).Should().Equal([activo, pendiente, pendiente]);
            filas[0].TextContent.Should().Contain("01/12/2026");
            filas[1].TextContent.Should().Contain("02/12/2026");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void El_aviso_con_lo_que_da_la_lectura_omite_las_filas_sin_dato_en_vez_de_dejarlas_vacias()
    {
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
        var aviso = new AvisoContratoTec(Tce, "Logística Delta Sur S.A.", "LD", null, null, 2, null, "Desde el 01/12/2026",
            null, null, [new CentroAvisoTec("Planta Norte", null, null, null, [])], null, null, TienePendientes: true);

        var dialogo = Render<AvisoContratoNuevo>(p => p.Add(x => x.Aviso, aviso).Add(x => x.Visible, true)).Find("[role=dialog]");

        dialogo.TextContent.Should().Contain("Logística Delta Sur S.A. te ha dado de alta 2 contratos de acceso");
        dialogo.TextContent.Should().Contain("Desde el 01/12/2026");
        dialogo.TextContent.Should().Contain("Planta Norte");
        dialogo.QuerySelectorAll("section [data-pieza=pastilla]").Should().BeEmpty();
        dialogo.QuerySelectorAll("dt").Select(d => d.TextContent).Should().Equal(["Vigencia"]);
        dialogo.TextContent.Should().NotContain("requisitos").And.NotContain("documentos de la Empresa").And.NotContain(", por ");
        Botones(dialogo).Should().Contain(["Más tarde", "Confirmar"]).And.NotContain("Rechazar");
    }

    // ---- Aviso que engancha el Inicio ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("es-ES", "Puedes confirmar al Cliente sin nombre disponible en")]
    [InlineData("ca-ES", "Pots confirmar el Client sense nom disponible a")]
    public void La_banda_de_contratos_activos_no_repite_el_rotulo_si_falta_el_nombre(string idioma, string frase)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            var mediador = new MediatorFalso
            {
                Avisos = [Dto(Tce, null, Contrato(Guid.NewGuid(), "Planta Norte", new DateOnly(2026, 12, 1), null, pendiente: false))],
            };
            Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));

            var cut = Render<AvisoContratoNuevoAlInicio>();

            cut.Find("[data-pieza=banda]").TextContent.Should().Contain(frase);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task El_par_con_solo_activos_se_queda_en_la_pagina_al_confirmar_el_par_con_pendientes()
    {
        var inicio = new DateOnly(2026, 12, 1);
        var mediador = new MediatorFalso
        {
            Avisos =
            [
                Dto(Tce, "Logística Delta Sur", Contrato(Guid.NewGuid(), "Planta Norte", inicio, null, pendiente: false)),
                Dto(OtroTce, "Frío Industrial", Contrato(Guid.NewGuid(), "Almacén Sur", inicio, null)),
            ],
        };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => Adaptador(mediador));

        var cut = Render<AvisoContratoNuevoAlInicio>();

        cut.Find("[role=dialog]").TextContent.Should().Contain("Frío Industrial").And.NotContain("Logística Delta Sur");
        cut.Find("[data-pieza=banda]").TextContent.Should().Contain("Logística Delta Sur").And.NotContain("Frío Industrial");
        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("[data-pieza=banda]").Should().ContainSingle().Which.TextContent.Should().Contain("Logística Delta Sur");
        mediador.Enviados.Should().Equal(new DecidirTenantTceCommand(OtroTce, Confirmar: true));
    }

    [Fact]
    public async Task Al_entrar_se_confirma_aviso_a_aviso_y_Mas_tarde_los_deja_para_la_proxima_vez()
    {
        var avisos = new AvisosEnCola(Aviso(Tce, "Logística Delta Sur S.A."), Aviso(OtroTce, "Frío Industrial Cierzo S.L."));
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var cut = Render<AvisoContratoNuevoAlInicio>();

        cut.Find("[role=dialog]").TextContent.Should().Contain("Logística Delta Sur S.A.");
        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Frío Industrial Cierzo S.L."));
        await Boton(cut, "Más tarde").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        avisos.Llamadas.Should().Equal($"confirmar:{Tce}");
    }

    [Fact]
    public async Task Al_entrar_un_aviso_que_no_se_pudo_registrar_se_queda_abierto_con_el_error()
    {
        var avisos = new AvisosEnCola(Aviso(Tce, "Logística Delta Sur S.A.")) { Respuesta = ResultadoAccionTec.Error };
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var cut = Render<AvisoContratoNuevoAlInicio>();

        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog]").TextContent.Should().Contain("No se ha podido registrar tu respuesta.");
        avisos.Llamadas.Should().Equal($"confirmar:{Tce}");
    }

    [Fact]
    public void Al_entrar_sin_avisos_o_si_la_lectura_falla_no_se_pinta_nada()
    {
        Services.AddScoped<IAvisoContratoTenantTec>(_ => new AvisosEnCola { Falla = true });

        Render<AvisoContratoNuevoAlInicio>().FindAll("[role=dialog]").Should().BeEmpty();
    }

    private static AvisoContratoTec Aviso(Guid id, string cliente) =>
        new(id, cliente, "XX", null, null, 1, null, "Desde el 01/12/2026", null, null, [], null, null, TienePendientes: true);

    private static List<string> Botones(IElement dialogo) =>
        dialogo.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ToList();

    private static IElement Boton(IRenderedComponent<IComponent> cut, string texto) =>
        cut.Find("[role=dialog]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == texto);

    private sealed class AvisosEnCola(params AvisoContratoTec[] avisos) : IAvisoContratoTenantTec
    {
        public bool Disponible => true;
        public bool Falla { get; init; }
        public ResultadoAccionTec Respuesta { get; init; } = ResultadoAccionTec.Hecho;
        public List<string> Llamadas { get; } = [];

        public Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default) =>
            Falla ? throw new InvalidOperationException("lectura caída (simulada)") : Task.FromResult<IReadOnlyList<AvisoContratoTec>>(avisos);

        public Task<ResultadoAccionTec> ConfirmarAsync(Guid clienteEmpresarialId, CancellationToken ct = default)
        {
            Llamadas.Add($"confirmar:{clienteEmpresarialId}");
            return Task.FromResult(Respuesta);
        }
    }

    private sealed class MediatorFalso : IMediator
    {
        public IReadOnlyList<AvisoContratoNuevoDto> Avisos { get; init; } = [];
        public Result<IReadOnlyList<AvisoContratoNuevoDto>>? Lectura { get; init; }
        public Result<DecisionTenantTceDto> Resultado { get; init; } =
            Result.Exito(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 0));
        public List<object> Enviados { get; } = [];
        public int Lecturas { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerAvisosContratoNuevoQuery)
            {
                Lecturas++;
                return Task.FromResult((TResponse)(object)(Lectura ?? Result.Exito(Avisos)));
            }
            Enviados.Add(request);
            return Task.FromResult((TResponse)(object)Resultado);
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
