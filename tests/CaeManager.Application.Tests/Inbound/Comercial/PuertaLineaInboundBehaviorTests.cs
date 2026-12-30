using System.Reflection;
using System.Runtime.CompilerServices;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.Comercial.Commands.DarDeBajaLineaInbound;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CancelarContratoAcceso;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Tests.Inbound.Comercial;

/// <summary>
/// <see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/> (ADR-013 N-5, R2-02): un <see cref="IComandoInbound"/> no
/// llega al handler si el Tenant activo no tiene la línea Inbound vigente; con ella, pasa; lo que no lleva el marcador pasa
/// sin leer nada. El contexto de lectura falso devuelve todas las filas, de todos los Tenants, para que el filtro probado
/// sea el del criterio compartido con <see cref="LineaInboundVigenteQuery"/> y no la RLS; la lectura real bajo
/// <c>cae_app_runtime</c> no la prueba esta capa.
/// </summary>
public class PuertaLineaInboundBehaviorTests
{
    private static readonly DateTime Ahora = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid TenantActivo = Guid.NewGuid();
    private static readonly Guid OtroTenant = Guid.NewGuid();

    private readonly List<ProductoContratado> _filas = [];

    private static CancelarContratoAccesoCommand Cancelacion()
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(1), null, null);
        return new(contrato.Id, contrato.Version);
    }

    private async Task<(TResponse Respuesta, bool LlegoAlHandler)> EjecutarAsync<TRequest, TResponse>(
        TRequest request, TResponse exito, Guid? tenantActivo, bool sinServicios = false) where TRequest : notnull
    {
        var servicios = new ServiceCollection();
        if (!sinServicios)
        {
            servicios.AddSingleton<ITenantActual>(new TenantFijo(tenantActivo));
            servicios.AddSingleton<TimeProvider>(new RelojFijo(Ahora));
            servicios.AddSingleton<ILineaInboundQueryContext>(new ContextoFalso(_filas));
        }

        await using var proveedor = servicios.BuildServiceProvider();
        var llego = false;
        var respuesta = await new PuertaLineaInboundBehavior<TRequest, TResponse>(proveedor)
            .Handle(request, _ => { llego = true; return Task.FromResult(exito); }, CancellationToken.None);
        return (respuesta, llego);
    }

    private ProductoContratado Contratar(Guid tenant, LineaProductoContratado linea = LineaProductoContratado.Inbound)
    {
        var inicio = Ahora.AddDays(-30);
        var producto = ProductoContratado.Contratar(linea, "cus_PagadorTalveg", TramoTrabajadoresActivos.De1A10,
            ModalidadSuscripcionAlta.Anual, inicio, ahoraUtc: Ahora);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(producto, tenant);
        _filas.Add(producto);
        return producto;
    }

    private static void DebeSerLaDenegacionDeLaPuerta(Result resultado)
    {
        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo);
        resultado.Error.Codigo.Should().StartWith("Autorizacion.", "es una denegación del pipeline (403 donde se distingue)");
        resultado.Error.Mensaje.Should().Be(CriterioDePapel.MensajeContextoNoEsDeValida,
            "reutiliza el texto de usuario existente, sin jerga interna");
    }

    /// <summary>Todos los <see cref="IComandoInbound"/> del ensamblado, para que ninguno quede fuera de la puerta.</summary>
    private static List<Type> TiposMarcados() =>
        typeof(IComandoInbound).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IComandoInbound).IsAssignableFrom(t))
            .ToList();

    /// <summary>Los marcados que la puerta cierra: todos salvo la salida de portería (O0-3).</summary>
    public static TheoryData<Type> ComandosInbound()
    {
        var datos = new TheoryData<Type>();
        foreach (var tipo in TiposMarcados().Where(t => t != typeof(RegistrarSalidaCommand) && t != typeof(RegistrarSalidaManualCommand)))
            datos.Add(tipo);
        return datos;
    }

    [Fact]
    public async Task La_salida_de_porteria_pasa_sin_la_linea_y_sin_leer_nada()
    {
        // O0-3 (DECISION_LOG del 2026-11-25): con una entrada abierta, siempre puede salir, también tras la baja de la línea.
        // Sin servicios registrados: si la puerta leyera la línea para la salida, lanzaría.
        typeof(IComandoInbound).IsAssignableFrom(typeof(RegistrarSalidaCommand)).Should().BeTrue(
            "control: la salida sigue marcada y pasa la guarda por servicio");

        var exito = Result.Exito(new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Salida,
            VeredictoRegistroAcceso.Autorizado, Ahora, false));
        var (respuesta, llego) = await EjecutarAsync(
            new RegistrarSalidaCommand(null, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), exito, TenantActivo, sinServicios: true);

        llego.Should().BeTrue();
        respuesta.Should().BeSameAs(exito);
    }

    [Fact]
    public async Task La_salida_manual_de_una_entrada_abierta_tambien_pasa_sin_la_linea()
    {
        var exito = Result.Exito(new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Salida,
            VeredictoRegistroAcceso.NoAutorizado, Ahora, false));
        var (respuesta, llego) = await EjecutarAsync(
            new RegistrarSalidaManualCommand(Guid.NewGuid(), Guid.NewGuid()), exito, TenantActivo, sinServicios: true);

        llego.Should().BeTrue();
        respuesta.Should().BeSameAs(exito);
    }

    [Fact]
    public async Task Rectificar_no_es_salir_y_no_hereda_la_exencion_de_linea()
    {
        var exito = Result.Exito(new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Rectificacion,
            VeredictoRegistroAcceso.NoAutorizado, Ahora, false));
        var (respuesta, llego) = await EjecutarAsync(
            new RegistrarSalidaManualCommand(Guid.NewGuid(), Guid.NewGuid()) { RectificarEntradaErronea = true }, exito, TenantActivo);
        llego.Should().BeFalse();
        DebeSerLaDenegacionDeLaPuerta(respuesta);
    }

    [Fact]
    public async Task La_entrada_de_porteria_si_se_cierra_sin_la_linea()
    {
        var exito = Result.Exito(new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Entrada,
            VeredictoRegistroAcceso.Autorizado, Ahora, false));
        var (respuesta, llego) = await EjecutarAsync(
            new RegistrarEntradaCommand(null, Guid.NewGuid(), Guid.NewGuid()), exito, TenantActivo);

        llego.Should().BeFalse("la exención es solo de la salida");
        DebeSerLaDenegacionDeLaPuerta(respuesta);
    }

    [Fact]
    public void El_inventario_de_comandos_marcados_no_esta_vacio()
    {
        // Control positivo del instrumento: si la reflexión no viera los comandos, la teoría de abajo pasaría vacía.
        TiposMarcados().Should().HaveCountGreaterThanOrEqualTo(44);
    }

    [Theory]
    [MemberData(nameof(ComandosInbound))]
    public async Task Ningun_comando_marcado_llega_al_handler_sin_la_linea_Inbound_vigente(Type tipo)
    {
        var solicitud = tipo.GetInterfaces().Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>));
        var comprobar = typeof(PuertaLineaInboundBehaviorTests)
            .GetMethod(nameof(ComprobarDenegacionAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(tipo, solicitud.GetGenericArguments().Single())
            .CreateDelegate<Func<Task>>(this);
        await comprobar();
    }

    private async Task ComprobarDenegacionAsync<TComando, TRespuesta>()
        where TComando : IRequest<TRespuesta>
        where TRespuesta : Result
    {
        Contratar(OtroTenant);
        Contratar(TenantActivo, LineaProductoContratado.OutboundGestionPropia);

        // El handler nunca debe ejecutarse, por lo que su valor de retorno no se usa.
        var (respuesta, llego) = await EjecutarAsync<TComando, TRespuesta>(
            (TComando)RuntimeHelpers.GetUninitializedObject(typeof(TComando)), default!, TenantActivo);

        llego.Should().BeFalse($"{typeof(TComando).Name} es del lado del Tenant TCE y el Tenant activo no tiene la línea Inbound");
        DebeSerLaDenegacionDeLaPuerta(respuesta);
    }

    [Fact]
    public async Task Con_la_linea_Inbound_vigente_el_comando_marcado_llega_al_handler()
    {
        Contratar(TenantActivo);

        var (respuesta, llego) = await EjecutarAsync(Cancelacion(), Result.Exito(), TenantActivo);

        llego.Should().BeTrue();
        respuesta.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task La_linea_Inbound_dada_de_baja_cierra_la_puerta()
    {
        // R2-02: un Tenant TCE que dio de baja la línea tampoco sigue escribiendo sobre sus contratos de acceso.
        Contratar(TenantActivo).Finalizar(Ahora.AddDays(-1), ahoraUtc: Ahora);

        var (respuesta, llego) = await EjecutarAsync(Cancelacion(), Result.Exito(), TenantActivo);

        llego.Should().BeFalse();
        DebeSerLaDenegacionDeLaPuerta(respuesta);
    }

    [Fact]
    public async Task El_fallo_de_un_comando_con_valor_es_un_Result_de_su_tipo()
    {
        var (respuesta, llego) = await EjecutarAsync(
            new CrearPlantillaRequisitosCommand(default, Guid.NewGuid()), Result.Exito(Guid.NewGuid()), TenantActivo);

        llego.Should().BeFalse();
        respuesta.EsExitoso.Should().BeFalse();
        respuesta.Error!.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo);
    }

    [Fact]
    public async Task Sin_Tenant_activo_falla_cerrado()
    {
        Contratar(TenantActivo);

        var (respuesta, llego) = await EjecutarAsync(Cancelacion(), Result.Exito(), null);

        llego.Should().BeFalse();
        DebeSerLaDenegacionDeLaPuerta(respuesta);
    }

    [Fact]
    public async Task Una_excepcion_al_leer_se_propaga()
    {
        var servicios = new ServiceCollection()
            .AddSingleton<ITenantActual>(new TenantFijo(TenantActivo))
            .AddSingleton<TimeProvider>(new RelojFijo(Ahora))
            .AddSingleton<ILineaInboundQueryContext>(new ContextoQueFalla());
        await using var proveedor = servicios.BuildServiceProvider();

        var accion = () => new PuertaLineaInboundBehavior<CancelarContratoAccesoCommand, Result>(proveedor)
            .Handle(Cancelacion(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        await accion.Should().ThrowAsync<InvalidOperationException>("una lectura caída no abre la puerta");
    }

    [Fact]
    public async Task Un_comando_no_marcado_del_lado_del_Tenant_TEC_pasa_sin_leer_nada()
    {
        // Sin servicios registrados: si la puerta resolviera algo para un comando sin marcador, lanzaría.
        var (_, llego) = await EjecutarAsync(
            (DarConsentimientoLecturaCommand)RuntimeHelpers.GetUninitializedObject(typeof(DarConsentimientoLecturaCommand)),
            Result.Exito(), TenantActivo, sinServicios: true);

        llego.Should().BeTrue("el lado del Tenant TEC no lleva IComandoInbound y no tiene línea Inbound que exigir");
    }

    [Fact]
    public async Task Un_comando_del_plano_de_Plataforma_pasa_sin_leer_nada()
    {
        var (_, llego) = await EjecutarAsync(new DarDeBajaLineaInboundCommand(Guid.NewGuid()), Result.Exito(Guid.NewGuid()), TenantActivo,
            sinServicios: true);

        llego.Should().BeTrue();
    }

    [Fact]
    public async Task Una_consulta_pasa_sin_leer_nada()
    {
        // Las páginas de Inbound se abren por URL directa (DECISION_LOG del 2026-11-24): la puerta no cierra las lecturas.
        var (_, llego) = await EjecutarAsync(new LineaInboundVigenteQuery(), false, TenantActivo, sinServicios: true);

        llego.Should().BeTrue();
    }

    private sealed class ContextoFalso(List<ProductoContratado> filas) : ILineaInboundQueryContext
    {
        public IQueryable<ProductoContratado> ProductosContratados => new TestAsyncQueryable<ProductoContratado>(filas.AsQueryable());
    }

    private sealed class ContextoQueFalla : ILineaInboundQueryContext
    {
        public IQueryable<ProductoContratado> ProductosContratados => throw new InvalidOperationException("lectura caída");
    }

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class RelojFijo(DateTime ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(ahora);
    }
}
