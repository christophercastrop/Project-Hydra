using CaeManager.Application.ApiKeys.Commands.RevocarClaveApi;
using CaeManager.Application.ApiKeys.Queries.ObtenerClavesApi;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Configuracion.Commands.ActualizarPresupuestoIa;
using CaeManager.Application.Configuracion.Commands.ActualizarSeguridadAcceso;
using CaeManager.Application.DocumentosIa.Queries;
using CaeManager.Application.Facturacion.Commands.EliminarTarifaCliente;
using CaeManager.Application.Importacion.Queries.ObtenerHistorialImportaciones;
using CaeManager.Application.Integraciones.Commands.DesconectarBuzon;
using CaeManager.Application.Integraciones.Queries.ComprobarAccesoBuzon;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Application.Retencion.Commands;
using CaeManager.Application.Tenants.Commands.RegistrarEncargoAdministracion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento.Commands.ActualizarLecturaIaGlobal;
using CaeManager.Application.TiposDocumento.Commands.EstablecerSoloConclusionAptitud;
using CaeManager.Application.Usuarios.Commands.CrearUsuario;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// <see cref="ExclusionesDelEncargoBehavior{TRequest,TResponse}"/> (decisión D-8, 2026-10-08): a
/// quien administra por Encargo de administración se le niegan las peticiones de la lista cerrada, y
/// solo a él. Un caso por área excluida, para que retirar un área de la lista ponga en rojo su caso.
/// </summary>
public class ExclusionesDelEncargoBehaviorTests
{
    private static readonly Guid EncargoVigente = Guid.NewGuid();

    public static TheoryData<string, ICommand> ComandosExcluidos => new()
    {
        { "ApiKeys", new RevocarClaveApiCommand(Guid.NewGuid(), Guid.NewGuid()) },
        { "Retencion", new CancelarPurgaCommand(Guid.NewGuid(), "motivo") },
        { "Facturacion", new EliminarTarifaClienteCommand(Guid.NewGuid()) },
        { "Integraciones (por tipo)", new DesconectarBuzonCommand(Guid.NewGuid()) },
        { "TiposDocumento (por tipo)", new ActualizarLecturaIaGlobalCommand(Guid.NewGuid(), true) },
        { "Marca de solo conclusión de aptitud (por tipo)", new EstablecerSoloConclusionAptitudCommand(Guid.NewGuid(), true) },
        { "Configuracion (por tipo)", new ActualizarPresupuestoIaCommand(10m) },
        { "Seguridad de acceso (por tipo)", new ActualizarSeguridadAccesoCommand(30, false) },
    };

    public static TheoryData<string, object> ConsultasExcluidas => new()
    {
        { "ApiKeys", new ObtenerClavesApiQuery(Guid.NewGuid()) },
        { "Importacion", new ObtenerHistorialImportacionesQuery() },
        { "Auditoria: detalle de un registro", new ObtenerRegistroAuditoriaPorIdQuery(Guid.NewGuid()) },
        { "Auditoria: registro del Tenant entero", new ObtenerAuditoriaQuery(null, null) },
        { "Auditoria: registro del Tenant por tipo de entidad", new ObtenerAuditoriaQuery("Trabajador", null) },
        { "DocumentosIa: auditoría de IA", new ObtenerAuditoriaIaQuery(null) },
        { "Integraciones: comprobar acceso a un buzón, con la guarda de Reconectar", new ComprobarAccesoBuzonQuery(Guid.NewGuid()) },
    };

    /// <summary>Lo que la cartera ya tenía, o el encargo abre a propósito: no se cierra de más.</summary>
    public static TheoryData<string, object> PeticionesPermitidas => new()
    {
        { "historial de una ficha", new ObtenerAuditoriaQuery("Trabajador", null, EntidadId: Guid.NewGuid()) },
        { "conexiones para Comunicaciones", new ObtenerConexionesIntegracionQuery() },
        { "alta de una cuenta", new CrearUsuarioCommand("nueva@x.test", "Nueva", "GestorCae", null, null, false, null) },
        { "el propio encargo decide con su autoridad", new RegistrarEncargoAdministracionCommand(Guid.NewGuid(), "c", null) },
    };

    [Theory]
    [MemberData(nameof(ComandosExcluidos))]
    public async Task A_quien_administra_por_encargo_un_comando_excluido_le_devuelve_el_fallo_sin_llegar_al_handler(
        string area, ICommand comando)
    {
        var (respuesta, llegoAlHandler) = await PasarAsync(comando, Result.Exito(), EncargoVigente);

        llegoAlHandler.Should().BeFalse($"{area} está fuera del encargo");
        respuesta.Error.Should().Be(ErroresEncargoAdministracion.ActoExcluido);
    }

    [Theory]
    [MemberData(nameof(ConsultasExcluidas))]
    public async Task A_quien_administra_por_encargo_una_consulta_excluida_se_le_interrumpe_antes_de_leer(
        string area, object consulta)
    {
        var llegoAlHandler = false;
        var behavior = new ExclusionesDelEncargoBehavior<object, string>(new EncargoFijo(EncargoVigente));

        var pasar = () => behavior.Handle(
            consulta, _ => { llegoAlHandler = true; return Task.FromResult("datos"); }, CancellationToken.None);

        await pasar.Should().ThrowAsync<ActoExcluidoDelEncargoException>($"{area} está fuera del encargo");
        llegoAlHandler.Should().BeFalse();
    }

    [Fact]
    public async Task Un_comando_excluido_que_devuelve_Result_de_T_falla_con_el_mismo_error()
    {
        var behavior = new ExclusionesDelEncargoBehavior<object, Result<Guid>>(new EncargoFijo(EncargoVigente));

        var respuesta = await behavior.Handle(
            new RevocarClaveApiCommand(Guid.NewGuid(), Guid.NewGuid()),
            _ => Task.FromResult(Result.Exito(Guid.NewGuid())), CancellationToken.None);

        respuesta.Error.Should().Be(ErroresEncargoAdministracion.ActoExcluido);
    }

    [Fact]
    public async Task Sin_encargo_que_eleve_las_mismas_peticiones_pasan()
    {
        // Administrador propio, rol de cartera sin encargo, Sesión Privilegiada, servicio de fondo:
        // este behavior no decide nada sobre ellos.
        foreach (var fila in ComandosExcluidos)
        {
            var (respuesta, llegoAlHandler) = await PasarAsync((ICommand)fila[1], Result.Exito(), encargo: null);
            llegoAlHandler.Should().BeTrue((string)fila[0]);
            respuesta.EsExitoso.Should().BeTrue();
        }

        foreach (var fila in ConsultasExcluidas)
        {
            var (respuesta, llegoAlHandler) = await PasarAsync(fila[1], "datos", encargo: null);
            llegoAlHandler.Should().BeTrue((string)fila[0]);
            respuesta.Should().Be("datos");
        }
    }

    [Theory]
    [MemberData(nameof(PeticionesPermitidas))]
    public async Task A_quien_administra_por_encargo_no_se_le_quita_lo_que_el_encargo_no_excluye(string caso, object peticion)
    {
        var encargo = new EncargoFijo(EncargoVigente);
        var behavior = new ExclusionesDelEncargoBehavior<object, string>(encargo);
        var llegoAlHandler = false;

        var respuesta = await behavior.Handle(
            peticion, _ => { llegoAlHandler = true; return Task.FromResult("datos"); }, CancellationToken.None);

        llegoAlHandler.Should().BeTrue(caso);
        respuesta.Should().Be("datos");
        encargo.VecesConsultado.Should().Be(0, "una petición que no está en la lista no paga la resolución del rol efectivo");
    }

    /// <summary>
    /// ADR-013, M0c: una petición sin área resuelta (sin <see cref="AreaDelEncargoAttribute"/> propia ni de una
    /// base; su espacio de nombres no cuenta) falla
    /// cerrado bajo encargo no pleno; sin encargo pasa.
    /// </summary>
    [Fact]
    public async Task Una_peticion_sin_area_resuelta_se_niega_a_quien_administra_por_encargo_y_pasa_sin_el()
    {
        var (bajoEncargo, llegoBajoEncargo) = await PasarAsync(new PeticionSinArea(), Result.Exito(), EncargoVigente);
        llegoBajoEncargo.Should().BeFalse("sin área no hay clasificación que la abra");
        bajoEncargo.Error.Should().Be(ErroresEncargoAdministracion.ActoExcluido);

        var (sinEncargo, llegoSinEncargo) = await PasarAsync(new PeticionSinArea(), Result.Exito(), encargo: null);
        llegoSinEncargo.Should().BeTrue("la restricción solo actúa sobre quien tiene el rol elevado por un encargo");
        sinEncargo.EsExitoso.Should().BeTrue();
    }

    private sealed record PeticionSinArea : ICommand;

    /// <summary>
    /// Codex r2 (#2241): las peticiones de flujo no pasan por los <see cref="IPipelineBehavior{TRequest,TResponse}"/>.
    /// <see cref="ExclusionesDelEncargoStreamBehavior{TRequest,TResponse}"/> les aplica la misma lista: excluida (aquí,
    /// sin área) bajo encargo no pleno se interrumpe antes del handler; sin encargo, o con encargo pleno, pasa.
    /// </summary>
    [Fact]
    public async Task Una_peticion_de_flujo_excluida_se_niega_bajo_encargo_no_pleno_y_pasa_sin_el_o_con_encargo_pleno()
    {
        ActosExcluidosDelEncargo.Excluye(new PeticionFlujoSinArea()).Should().BeTrue("control: sin área queda excluida");

        var (llegoBajoEncargo, errorBajoEncargo) = await RecorrerFlujoAsync(new PeticionFlujoSinArea(), EncargoVigente);
        errorBajoEncargo.Should().BeOfType<ActoExcluidoDelEncargoException>();
        llegoBajoEncargo.Should().BeFalse("el handler del flujo no llega a invocarse");

        var (llegoSinEncargo, errorSinEncargo) = await RecorrerFlujoAsync(new PeticionFlujoSinArea(), encargo: null);
        errorSinEncargo.Should().BeNull();
        llegoSinEncargo.Should().BeTrue("la restricción solo actúa sobre quien tiene el rol elevado por un encargo");

        var (llegoPleno, errorPleno) = await RecorrerFlujoAsync(new PeticionFlujoSinArea(), EncargoVigente, pleno: true);
        errorPleno.Should().BeNull();
        llegoPleno.Should().BeTrue("con encargo pleno no rige la lista");
    }

    [Fact]
    public async Task El_flujo_de_Mi_trabajo_sigue_permitido_bajo_encargo_no_pleno()
    {
        var peticion = new CaeManager.Application.Bandeja.Queries.ObtenerMiTrabajoAgregado.ObtenerMiTrabajoPorPartesQuery();
        ActosExcluidosDelEncargo.AreaDe(peticion.GetType()).Should().Be("Bandeja");

        var (llego, error) = await RecorrerFlujoAsync(peticion, EncargoVigente);

        error.Should().BeNull();
        llego.Should().BeTrue("Bandeja es un área permitida: clasificar el flujo no cambia lo que ya abría");
    }

    /// <summary>
    /// Composición real: <c>AddApplication</c> registra el behavior de flujo y MediatR 12 lo ejecuta en
    /// <see cref="IMediator.CreateStream{TResponse}"/>. Sin el registro, el flujo excluido llegaría al handler.
    /// </summary>
    [Fact]
    public async Task AddApplication_aplica_las_exclusiones_del_encargo_a_las_peticiones_de_flujo()
    {
        var servicios = new ServiceCollection();
        servicios.AddApplication();
        servicios.AddScoped<IEncargoDeAdministracionActual>(_ => new EncargoFijo(EncargoVigente));
        var handler = new HandlerFlujoSinArea();
        servicios.AddSingleton<IStreamRequestHandler<PeticionFlujoSinArea, int>>(handler);
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var mediador = ambito.ServiceProvider.GetRequiredService<IMediator>();

        var recorrer = async () =>
        {
            await foreach (var _ in mediador.CreateStream(new PeticionFlujoSinArea()))
            {
            }
        };

        await recorrer.Should().ThrowAsync<ActoExcluidoDelEncargoException>();
        handler.Invocado.Should().BeFalse();
    }

    private static async Task<(bool LlegoAlHandler, Exception? Error)> RecorrerFlujoAsync<TRequest>(
        TRequest peticion, Guid? encargo, bool pleno = false)
        where TRequest : notnull
    {
        var llegoAlHandler = false;
        var behavior = new ExclusionesDelEncargoStreamBehavior<TRequest, int>(new EncargoFijo(encargo, pleno));

        async IAsyncEnumerable<int> Handler()
        {
            llegoAlHandler = true;
            yield return 1;
            await Task.CompletedTask;
        }

        try
        {
            await foreach (var _ in behavior.Handle(peticion, Handler, CancellationToken.None))
            {
            }
        }
        catch (Exception ex)
        {
            return (llegoAlHandler, ex);
        }

        return (llegoAlHandler, null);
    }

    /// <summary>Sin marca y fuera de un área (no está en el diccionario de Application): sin área, excluida.</summary>
    public sealed record PeticionFlujoSinArea : IStreamRequest<int>;

    private sealed class HandlerFlujoSinArea : IStreamRequestHandler<PeticionFlujoSinArea, int>
    {
        public bool Invocado { get; private set; }

        public async IAsyncEnumerable<int> Handle(
            PeticionFlujoSinArea request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Invocado = true;
            yield return 1;
            await Task.CompletedTask;
        }
    }

    // Decisión del 2026-10-15: en un Tenant sin Administrador propio, el Operador CAE externo con
    // encargo es Administrador pleno, sin excepciones.
    [Fact]
    public async Task Con_encargo_pleno_ninguna_peticion_excluida_se_interrumpe()
    {
        foreach (var fila in ComandosExcluidos)
        {
            var (respuesta, llegoAlHandler) = await PasarAsync((ICommand)fila[1], Result.Exito(), EncargoVigente, pleno: true);
            llegoAlHandler.Should().BeTrue((string)fila[0]);
            respuesta.EsExitoso.Should().BeTrue();
        }

        foreach (var fila in ConsultasExcluidas)
        {
            var (respuesta, llegoAlHandler) = await PasarAsync(fila[1], "datos", EncargoVigente, pleno: true);
            llegoAlHandler.Should().BeTrue((string)fila[0]);
            respuesta.Should().Be("datos");
        }
    }

    private static async Task<(TResponse Respuesta, bool LlegoAlHandler)> PasarAsync<TRequest, TResponse>(
        TRequest peticion, TResponse respuestaDelHandler, Guid? encargo, bool pleno = false)
        where TRequest : notnull
    {
        var llegoAlHandler = false;
        var behavior = new ExclusionesDelEncargoBehavior<TRequest, TResponse>(new EncargoFijo(encargo, pleno));

        var respuesta = await behavior.Handle(
            peticion, _ => { llegoAlHandler = true; return Task.FromResult(respuestaDelHandler); }, CancellationToken.None);

        return (respuesta, llegoAlHandler);
    }

    private sealed class EncargoFijo(Guid? encargo, bool pleno = false) : IEncargoDeAdministracionActual
    {
        public int VecesConsultado { get; private set; }

        public Task<Guid?> EncargoQueElevaAsync()
        {
            VecesConsultado++;
            return Task.FromResult(encargo);
        }

        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => encargo;

        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult(pleno ? encargo : null);

        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => pleno && encargo is not null;
    }
}
