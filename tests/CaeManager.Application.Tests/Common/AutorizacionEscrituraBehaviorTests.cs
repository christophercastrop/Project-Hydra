using CaeManager.Application.Asignaciones.Commands.CrearAsignacion;
using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Asignaciones.Commands.DarDeBajaAsignaciones;
using CaeManager.Application.Centros.Commands.CrearCanalGestion;
using CaeManager.Application.Centros.Commands.EditarCanalGestion;
using CaeManager.Application.Centros.Commands.EditarCentro;
using CaeManager.Application.Centros.Commands.EliminarCanalGestion;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Centros.Commands.MarcarCanalGestionPrincipal;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.DetectarActualizacionDocumentoDesdeAdjunto;
using CaeManager.Application.Documentos.Commands.DetectarCamposDocumento;
using CaeManager.Application.Plantillas.Commands.DetectarCamposPlantilla;
using CaeManager.Application.Plataforma.Commands.AbrirSesionPrivilegiada;
using CaeManager.Application.Contactos.Commands.EliminarContactoAgenda;
using CaeManager.Application.Contactos.Commands.FijarNotaContactoAgenda;
using CaeManager.Application.Contactos.Commands.GuardarContactoAgenda;
using CaeManager.Application.Contactos.Queries.ObtenerAgendaContactos;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.GuardarSelloEmpresa;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresa;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresaEmpleadora;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionAusente;
using CaeManager.Application.Trabajadores.Commands.ResolverDeteccionNuevo;
using CaeManager.Application.Visitas.Commands.CrearVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Common;

public class AutorizacionEscrituraBehaviorTests
{
    // Lo que decide es la interfaz ICommand, no el sufijo del nombre — ver
    // AutorizacionEscrituraBehavior y el test de al lado que lo demuestra.
    private record FalsoCommand : ICommand;
    private record FalsoConValorCommand : ICommand<Guid>;
    private record FalsaQuery : IRequest<string>;

    // Se llama "Command" pero no implementa ICommand: el behavior lo deja
    // pasar. Es exactamente el agujero que antes abría un typo en el nombre,
    // solo que ahora al revés — y quien lo cierra es ArquitecturaCommandsTests,
    // que falla si un tipo *Command del ensamblado de Application no
    // implementa ICommand. Este test existe para dejar constancia de que la
    // red de seguridad es ese test de arquitectura, no el behavior.
    private record FalsoSinInterfazCommand : IRequest<Result>;

    // PD-A3: comando marcado, para distinguir de FalsoCommand en las pruebas
    // de la tercera condición.
    private record FalsoComandoDeAprovisionamiento : ICommand, IComandoDeAprovisionamiento;
    private record FalsoComandoDeRestablecimiento : ICommand, IComandoDeRestablecimientoSegundoFactor;

    private record FalsoComandoDeConcesionAdministrador : ICommand, IComandoDeConcesionAdministrador;
    private record FalsoComandoDeAjusteSegundoFactor : ICommand, IComandoDeAjusteSegundoFactorTenant;

    private record FalsoComandoDeRevocacion : ICommand, IComandoDeRevocacionOperadorCaeExterno;

    // Autoservicio: escribe solo datos del propio usuario.
    private record FalsoComandoDeAutoservicio : ICommand, IComandoDeAutoservicio;
    private record FalsoComandoDeAutoservicioConValor : ICommand<Guid>, IComandoDeAutoservicio;

    // Los dos marcadores a la vez: en Application no existe (lo impiden los inventarios de Architecture.Tests), y este doble
    // fija qué decide el behavior si llegara a existir.
    private record FalsoComandoDeControlAccesoYAutoservicio : ICommand, IComandoDeControlAcceso, IComandoDeAutoservicio;

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    public async Task Bloquea_un_command_con_resultado_simple_para_roles_de_solo_lectura(string rol)
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new FalsoCommand(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.SoloLectura");
        siguienteFueLlamado.Should().BeFalse();
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    public async Task Bloquea_un_command_con_resultado_generico_para_roles_de_solo_lectura(string rol)
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoConValorCommand, Result<Guid>>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);

        var resultado = await behavior.Handle(
            new FalsoConValorCommand(), _ => Task.FromResult(Result.Exito(Guid.NewGuid())), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.SoloLectura");
    }

    // La portería (rol ControlAcceso) registra entradas y salidas: los dos comandos llevan IComandoDeControlAcceso (decisión
    // del 2026-11-23, opción B). El behavior abre el rol; el Centro lo acota el handler (ComprobarCredencialTests.Registrar).
    [Fact]
    public async Task La_porteria_registra_una_entrada()
    {
        (await PasaConRol(new RegistrarEntradaCommand("token", Guid.NewGuid(), Guid.NewGuid()), "ControlAcceso"))
            .Should().BeNull("el behavior deja pasar al handler");
    }

    [Fact]
    public async Task La_porteria_registra_una_salida()
    {
        (await PasaConRol(new RegistrarSalidaCommand("token", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), "ControlAcceso"))
            .Should().BeNull("el behavior deja pasar al handler");
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)]
    [InlineData("RolInventado")]
    public async Task Un_rol_de_solo_lectura_distinto_de_ControlAcceso_no_registra(string? rol)
    {
        (await PasaConRol(new RegistrarEntradaCommand("token", Guid.NewGuid(), Guid.NewGuid()), rol))
            .Should().Be("Autorizacion.SoloLectura");
        (await PasaConRol(new RegistrarSalidaCommand("token", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), rol))
            .Should().Be("Autorizacion.SoloLectura");
    }

    /// <summary>
    /// La excepción no convierte a ControlAcceso en rol de escritura: todo comando de Application que no lleve
    /// <see cref="IComandoDeControlAcceso"/> (ni <see cref="IComandoDeAutoservicio"/>, que pasa con cualquier rol reconocido)
    /// sigue denegado, del módulo Inbound o de fuera. Recorre el ensamblado entero, no una muestra.
    /// </summary>
    [Fact]
    public async Task La_porteria_no_ejecuta_ningun_otro_comando_de_Application()
    {
        var comandos = typeof(ICommandBase).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false }
                        && typeof(ICommandBase).IsAssignableFrom(t)
                        && !typeof(IComandoDeControlAcceso).IsAssignableFrom(t)
                        && !typeof(IComandoDeAutoservicio).IsAssignableFrom(t))
            .ToList();

        // Control del instrumento: ve un comando de escritura de Inbound (y del propio rol: asignar Centros a la portería) y
        // uno de fuera de Inbound; y el mismo instrumento deja pasar a un rol con escritura.
        comandos.Should().Contain([
            typeof(CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso.AsignarCentrosControlAccesoCommand),
            typeof(CrearVisitaCommand),
        ]);
        (await PasaConRol(typeof(CrearVisitaCommand), "GestorCae")).Should().BeNull();

        var pasan = new List<string>();
        foreach (var tipo in comandos)
            if (await PasaConRol(tipo, "ControlAcceso") != "Autorizacion.SoloLectura") pasan.Add(tipo.Name);

        pasan.Should().BeEmpty("ControlAcceso solo ejecuta los comandos marcados IComandoDeControlAcceso");
    }

    /// <summary>
    /// Un comando con IComandoDeControlAcceso e IComandoDeAutoservicio a la vez decide por el marcador más estrecho: pasan
    /// los roles con escritura y la portería, y los demás roles reconocidos (que el autoservicio admitiría) siguen
    /// denegados. Fija el orden del <c>switch</c> de elección de lista del behavior: si el autoservicio fuera primero,
    /// Consulta y Cliente pasarían.
    /// </summary>
    [Theory]
    [InlineData("Administrador", true)]
    [InlineData("DireccionCae", true)]
    [InlineData("CoordinadorCae", true)]
    [InlineData("GestorCae", true)]
    [InlineData("ControlAcceso", true)]
    [InlineData("Consulta", false)]
    [InlineData("Cliente", false)]
    [InlineData(null, false)]
    public async Task Con_los_dos_marcadores_decide_el_de_control_de_acceso(string? rol, bool pasa)
    {
        var codigo = await PasaConRol(new FalsoComandoDeControlAccesoYAutoservicio(), rol);

        if (pasa)
            codigo.Should().BeNull();
        else
            codigo.Should().Be("Autorizacion.SoloLectura");
    }

    [Fact]
    public async Task Abrir_una_sesion_con_Consulta_devuelve_el_codigo_que_traduce_la_pantalla()
    {
        (await PasaConRol(typeof(AbrirSesionPrivilegiadaCommand), "Consulta"))
            .Should().Be("Autorizacion.SoloLectura");
    }

    /// <summary><c>null</c> si el behavior llama al siguiente paso; si no, el código del error con el que deniega.</summary>
    private static Task<string?> PasaConRol(object comando, string? rol) => PasaConRol(comando.GetType(), rol, comando);

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    public async Task La_deteccion_de_campos_de_plantilla_exige_escritura_antes_de_invocar_el_handler(string rol)
    {
        (await PasaConRol(typeof(DetectarCamposPlantillaCommand), rol)).Should().Be("Autorizacion.SoloLectura");
        (await PasaConRol(typeof(DetectarCamposPlantillaCommand), "GestorCae")).Should().BeNull();
    }

    [Theory]
    [InlineData("Administrador", null)]
    [InlineData("DireccionCae", null)]
    [InlineData("CoordinadorCae", null)]
    [InlineData("GestorCae", null)]
    [InlineData("Consulta", "Autorizacion.SoloLectura")]
    [InlineData("Cliente", "Autorizacion.SoloLectura")]
    [InlineData("ControlAcceso", "Autorizacion.SoloLectura")]
    [InlineData(null, "Autorizacion.SoloLectura")]
    public async Task La_deteccion_documental_exige_escritura_tanto_en_subida_como_en_adjunto(string? rol, string? rechazo)
    {
        (await PasaConRol(typeof(DetectarCamposDocumentoCommand), rol)).Should().Be(rechazo);
        (await PasaConRol(typeof(DetectarActualizacionDocumentoDesdeAdjuntoCommand), rol)).Should().Be(rechazo);
    }

    private static Task<string?> PasaConRol(Type tipo, string? rol, object? comando = null)
    {
        var respuesta = tipo.GetInterfaces()
            .Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>))
            .GetGenericArguments()[0];
        var metodo = typeof(AutorizacionEscrituraBehaviorTests)
            .GetMethod(nameof(PasaConRolGenerico), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(tipo, respuesta);
        return (Task<string?>)metodo.Invoke(
            null, [comando ?? System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(tipo), rol])!;
    }

    private static async Task<string?> PasaConRolGenerico<TComando, TRespuesta>(TComando comando, string? rol)
        where TComando : notnull
        where TRespuesta : Result
    {
        var behavior = new AutorizacionEscrituraBehavior<TComando, TRespuesta>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(comando, _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult<TRespuesta>(null!);
        }, CancellationToken.None);

        return siguienteFueLlamado ? null : resultado.Error.Codigo;
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("DireccionCae")]
    public async Task Deja_pasar_un_command_para_roles_con_permiso_de_escritura(string rol)
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("RolInventado")]
    public async Task Bloquea_un_command_cuando_no_hay_un_rol_de_escritura_reconocible(string? rol)
    {
        // Lista blanca, no lista negra (hallazgo N-5 de Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md).
        // "Sin rol" ocurre de verdad en dos casos: un usuario que aún no lo
        // tiene asignado, y un Operador Delegado cuya delegación se revocó
        // mientras su token de selección seguía vigente — ahí
        // ObtenerRolEfectivoAsync devuelve null a propósito.
        var behavior = new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new FalsoCommand(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.SoloLectura");
        siguienteFueLlamado.Should().BeFalse();
    }

    [Fact]
    public async Task No_bloquea_una_query_ni_siquiera_para_roles_de_solo_lectura()
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsaQuery, string>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Consulta"), SinSesionPrivilegiada, SinTenant);

        var resultado = await behavior.Handle(new FalsaQuery(), _ => Task.FromResult("ok"), CancellationToken.None);

        resultado.Should().Be("ok");
    }

    [Fact]
    public async Task Un_tipo_llamado_Command_sin_ICommand_no_lo_autoriza_el_behavior()
    {
        // No es el comportamiento deseable, es el comportamiento real: el
        // behavior ya no mira nombres. Quien impide que esto exista en el
        // código de producción es ArquitecturaCommandsTests.
        var behavior = new AutorizacionEscrituraBehavior<FalsoSinInterfazCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Consulta"), SinSesionPrivilegiada, SinTenant);

        var resultado = await behavior.Handle(
            new FalsoSinInterfazCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    // ── Autoservicio: lo propio del usuario, con cualquier rol reconocido ──

    [Theory]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData("GestorCae")]
    public async Task Un_comando_de_autoservicio_pasa_con_cualquier_rol_reconocido(string rol)
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAutoservicio, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new FalsoComandoDeAutoservicio(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        siguienteFueLlamado.Should().BeTrue();
    }

    [Fact]
    public async Task Un_comando_de_autoservicio_con_resultado_generico_tambien_pasa_para_Consulta()
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAutoservicioConValor, Result<Guid>>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Consulta"), SinSesionPrivilegiada, SinTenant);

        var resultado = await behavior.Handle(
            new FalsoComandoDeAutoservicioConValor(), _ => Task.FromResult(Result.Exito(Guid.NewGuid())), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("RolInventado")]
    public async Task Un_comando_de_autoservicio_sigue_bloqueado_sin_rol_reconocible(string? rol)
    {
        // La exención es de la lista de escritura, no de la lista blanca: el caso
        // del Operador Delegado con la delegación revocada (rol null) sigue cerrado.
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAutoservicio, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new FalsoComandoDeAutoservicio(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.SoloLectura");
        siguienteFueLlamado.Should().BeFalse();
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.SoporteLectura)]
    [InlineData(CapacidadPrivilegio.Impersonacion)]
    [InlineData(CapacidadPrivilegio.AdminPlataforma)]
    [InlineData(CapacidadPrivilegio.BreakGlass)]
    public async Task Una_sesion_privilegiada_no_escribe_ni_un_comando_de_autoservicio(CapacidadPrivilegio capacidad)
    {
        // El soporte de plataforma no acepta términos ni guarda filtros en nombre de
        // nadie: bajo impersonación, la aceptación quedaría atribuida al usuario
        // simulado. La rama de sesión privilegiada decide antes que el marcador.
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAutoservicio, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Consulta"),
            new SesionPrivilegiadaActualFalsa(SesionCon(capacidad)), SinTenant);
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new FalsoComandoDeAutoservicio(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        siguienteFueLlamado.Should().BeFalse();
    }

    [Fact]
    public async Task Una_sesion_de_aprovisionamiento_no_escribe_un_comando_de_autoservicio()
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAutoservicio, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.Aprovisionamiento, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeAutoservicio(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.ComandoFueraDelAprovisionamiento");
    }

    /// <summary>
    /// D-4 (#2005, contrato del 2026-11-15): Soporte TALVEG no reabre el expediente de una Visita. Bajo cualquier
    /// Sesión Privilegiada, también impersonando a un Gestor CAE, la reapertura se deniega antes del handler: el camino
    /// de escritura de la impersonación (ADR-011 § 4bis.2) no existe todavía.
    /// </summary>
    [Theory]
    [InlineData(CapacidadPrivilegio.SoporteLectura)]
    [InlineData(CapacidadPrivilegio.Impersonacion)]
    [InlineData(CapacidadPrivilegio.AdminPlataforma)]
    [InlineData(CapacidadPrivilegio.BreakGlass)]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento)]
    public async Task Bajo_sesion_privilegiada_no_se_reabre_el_expediente_de_una_visita(CapacidadPrivilegio capacidad)
    {
        var tenant = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<CaeManager.Application.Visitas.Commands.ReabrirExpedienteVisita.ReabrirExpedienteVisitaCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"),
            new SesionPrivilegiadaActualFalsa(SesionCon(capacidad, tenant)), new TenantActualFalso(tenant));
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(
            new CaeManager.Application.Visitas.Commands.ReabrirExpedienteVisita.ReabrirExpedienteVisitaCommand(Guid.NewGuid(), Guid.NewGuid(), "motivo"),
            _ =>
            {
                siguienteFueLlamado = true;
                return Task.FromResult(Result.Exito());
            }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        siguienteFueLlamado.Should().BeFalse();
    }

    // ── Plano 3: sesiones privilegiadas de plataforma ──────────────────────

    [Theory]
    [InlineData(CapacidadPrivilegio.SoporteLectura)]
    [InlineData(CapacidadPrivilegio.Impersonacion)]
    [InlineData(CapacidadPrivilegio.AdminPlataforma)]
    public async Task Una_sesion_privilegiada_sin_capacidad_de_escritura_bloquea_todo_command(
        CapacidadPrivilegio capacidad)
    {
        // El rol se pone a "Administrador" a propósito: es el peor caso real —
        // un técnico de TALVEG que es Administrador en SU tenant abriendo el de
        // un cliente. Si la denegación dependiera del rol, este test pasaría de
        // largo; depende de la vía de acceso, que es lo correcto.
        var behavior = new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(SesionCon(capacidad)), SinTenant);

        var siguienteFueLlamado = false;
        var resultado = await behavior.Handle(new FalsoCommand(), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.SesionPrivilegiadaSoloLectura");
        siguienteFueLlamado.Should().BeFalse();
    }

    [Fact]
    public async Task BreakGlass_tambien_bloquea_mientras_no_exista_su_camino_de_escritura()
    {
        // BreakGlass sí tiene capacidad de escritura en el modelo, pero lo que
        // la hace aceptable —motivo, ventana, traza y revisión posterior— es
        // una fase propia que todavía no está construida. Denegar es lo
        // correcto hasta entonces, y con un código distinto para que se vea que
        // es una fase pendiente y no la regla permanente de solo lectura.
        var behavior = new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.BreakGlass)), SinTenant);

        var resultado = await behavior.Handle(
            new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.BreakGlassSinCaminoDeEscritura");
    }

    // ── ADR-011 § 8.7, punto 3: la sesión de restablecimiento de 2FA ────────────────

    [Fact]
    public async Task Restablecimiento_deja_pasar_su_comando_marcado_dentro_del_tenant_objetivo()
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeRestablecimiento, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.RestablecimientoSegundoFactor, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeRestablecimiento(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("con rol efectivo nulo: la sesión no da rol de negocio, da un acto");
    }

    [Fact]
    public async Task Restablecimiento_bloquea_cualquier_otro_comando_incluido_uno_de_aprovisionamiento()
    {
        var tenantObjetivo = Guid.NewGuid();
        var sesion = SesionCon(CapacidadPrivilegio.RestablecimientoSegundoFactor, tenantObjetivo);

        var normal = await new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);
        var aprovisionamiento = await new AutorizacionEscrituraBehavior<FalsoComandoDeAprovisionamiento, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoComandoDeAprovisionamiento(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        normal.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDelRestablecimiento");
        aprovisionamiento.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDelRestablecimiento",
            "una capacidad no es la llave de los comandos de otra");
    }

    [Fact]
    public async Task Restablecimiento_bloquea_su_comando_fuera_del_tenant_objetivo()
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeRestablecimiento, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.RestablecimientoSegundoFactor, Guid.NewGuid())),
            new TenantActualFalso(Guid.NewGuid()));

        var resultado = await behavior.Handle(
            new FalsoComandoDeRestablecimiento(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Autorizacion.RestablecimientoFueraDelTenantObjetivo");
    }

    // ── Decisión del 2026-10-30: la sesión de concesión de Administrador por Plataforma ──

    [Fact]
    public async Task ConcesionAdministrador_deja_pasar_su_comando_marcado_dentro_del_tenant_objetivo()
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeConcesionAdministrador, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.ConcesionAdministrador, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeConcesionAdministrador(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("con rol efectivo nulo: la sesión no da rol de negocio, da un acto");
    }

    [Fact]
    public async Task ConcesionAdministrador_bloquea_cualquier_otro_comando_incluido_el_de_revocacion()
    {
        var tenantObjetivo = Guid.NewGuid();
        var sesion = SesionCon(CapacidadPrivilegio.ConcesionAdministrador, tenantObjetivo);

        var normal = await new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);
        var revocacion = await new AutorizacionEscrituraBehavior<FalsoComandoDeRevocacion, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoComandoDeRevocacion(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        normal.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDeLaConcesionAdministrador");
        revocacion.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDeLaConcesionAdministrador",
            "una capacidad no es la llave de los comandos de otra");
    }

    [Fact]
    public async Task ConcesionAdministrador_bloquea_su_comando_fuera_del_tenant_objetivo()
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeConcesionAdministrador, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.ConcesionAdministrador, Guid.NewGuid())),
            new TenantActualFalso(Guid.NewGuid()));

        var resultado = await behavior.Handle(
            new FalsoComandoDeConcesionAdministrador(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Autorizacion.ConcesionAdministradorFueraDelTenantObjetivo");
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.SoporteLectura, "Autorizacion.SesionPrivilegiadaSoloLectura")]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento, "Autorizacion.ComandoFueraDelAprovisionamiento")]
    [InlineData(CapacidadPrivilegio.RestablecimientoSegundoFactor, "Autorizacion.ComandoFueraDelRestablecimiento")]
    [InlineData(CapacidadPrivilegio.RevocacionOperadorCaeExterno, "Autorizacion.ComandoFueraDeLaRevocacion")]
    public async Task El_comando_de_ConcesionAdministrador_no_pasa_con_otra_capacidad(CapacidadPrivilegio capacidad, string codigo)
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeConcesionAdministrador, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(SesionCon(capacidad, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeConcesionAdministrador(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be(codigo);
    }

    // ── Decisión del 2026-11-08: la sesión de ajuste del segundo factor del Tenant por Plataforma ──

    [Fact]
    public async Task AjusteSegundoFactorTenant_deja_pasar_su_comando_marcado_dentro_del_tenant_objetivo()
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAjusteSegundoFactor, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.AjusteSegundoFactorTenant, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeAjusteSegundoFactor(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("con rol efectivo nulo: la sesión no da rol de negocio, da un acto");
    }

    [Fact]
    public async Task AjusteSegundoFactorTenant_bloquea_cualquier_otro_comando_incluido_el_de_concesion()
    {
        var tenantObjetivo = Guid.NewGuid();
        var sesion = SesionCon(CapacidadPrivilegio.AjusteSegundoFactorTenant, tenantObjetivo);

        var normal = await new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);
        var concesion = await new AutorizacionEscrituraBehavior<FalsoComandoDeConcesionAdministrador, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoComandoDeConcesionAdministrador(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        normal.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDelAjusteSegundoFactor");
        concesion.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDelAjusteSegundoFactor",
            "una capacidad no es la llave de los comandos de otra");
    }

    [Fact]
    public async Task AjusteSegundoFactorTenant_bloquea_su_comando_fuera_del_tenant_objetivo()
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAjusteSegundoFactor, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.AjusteSegundoFactorTenant, Guid.NewGuid())),
            new TenantActualFalso(Guid.NewGuid()));

        var resultado = await behavior.Handle(
            new FalsoComandoDeAjusteSegundoFactor(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Autorizacion.AjusteSegundoFactorFueraDelTenantObjetivo");
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.SoporteLectura, "Autorizacion.SesionPrivilegiadaSoloLectura")]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento, "Autorizacion.ComandoFueraDelAprovisionamiento")]
    [InlineData(CapacidadPrivilegio.RestablecimientoSegundoFactor, "Autorizacion.ComandoFueraDelRestablecimiento")]
    [InlineData(CapacidadPrivilegio.RevocacionOperadorCaeExterno, "Autorizacion.ComandoFueraDeLaRevocacion")]
    [InlineData(CapacidadPrivilegio.ConcesionAdministrador, "Autorizacion.ComandoFueraDeLaConcesionAdministrador")]
    public async Task El_comando_de_AjusteSegundoFactorTenant_no_pasa_con_otra_capacidad(CapacidadPrivilegio capacidad, string codigo)
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAjusteSegundoFactor, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(SesionCon(capacidad, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeAjusteSegundoFactor(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be(codigo);
    }

    // ── Enmienda de ADR-004 § 12.2 (2026-10-26): la sesión de revocación por Soporte ──

    [Fact]
    public async Task Revocacion_deja_pasar_su_comando_marcado_dentro_del_tenant_objetivo()
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeRevocacion, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.RevocacionOperadorCaeExterno, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeRevocacion(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("con rol efectivo nulo: la sesión no da rol de negocio, da un acto");
    }

    [Fact]
    public async Task Revocacion_bloquea_cualquier_otro_comando_incluido_el_de_restablecimiento()
    {
        var tenantObjetivo = Guid.NewGuid();
        var sesion = SesionCon(CapacidadPrivilegio.RevocacionOperadorCaeExterno, tenantObjetivo);

        var normal = await new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);
        var restablecimiento = await new AutorizacionEscrituraBehavior<FalsoComandoDeRestablecimiento, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
                new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoComandoDeRestablecimiento(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        normal.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDeLaRevocacion");
        restablecimiento.Error!.Codigo.Should().Be("Autorizacion.ComandoFueraDeLaRevocacion",
            "una capacidad no es la llave de los comandos de otra");
    }

    [Fact]
    public async Task Revocacion_bloquea_su_comando_fuera_del_tenant_objetivo()
    {
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeRevocacion, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.RevocacionOperadorCaeExterno, Guid.NewGuid())),
            new TenantActualFalso(Guid.NewGuid()));

        var resultado = await behavior.Handle(
            new FalsoComandoDeRevocacion(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be("Autorizacion.RevocacionFueraDelTenantObjetivo");
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.SoporteLectura, "Autorizacion.SesionPrivilegiadaSoloLectura")]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento, "Autorizacion.ComandoFueraDelAprovisionamiento")]
    [InlineData(CapacidadPrivilegio.RestablecimientoSegundoFactor, "Autorizacion.ComandoFueraDelRestablecimiento")]
    public async Task El_comando_de_revocacion_no_pasa_con_otra_capacidad(CapacidadPrivilegio capacidad, string codigo)
    {
        var tenantObjetivo = Guid.NewGuid();
        var resultado = await new AutorizacionEscrituraBehavior<FalsoComandoDeRevocacion, Result>(
                new CurrentUserServiceFalso(Guid.NewGuid(), rol: null),
                new SesionPrivilegiadaActualFalsa(SesionCon(capacidad, tenantObjetivo)),
                new TenantActualFalso(tenantObjetivo))
            .Handle(new FalsoComandoDeRevocacion(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be(codigo);
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.SoporteLectura, "Autorizacion.SesionPrivilegiadaSoloLectura")]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento, "Autorizacion.ComandoFueraDelAprovisionamiento")]
    public async Task Otra_capacidad_no_deja_pasar_el_comando_de_restablecimiento(
        CapacidadPrivilegio capacidad, string codigoEsperado)
    {
        var tenantObjetivo = Guid.NewGuid();
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeRestablecimiento, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(SesionCon(capacidad, tenantObjetivo)),
            new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeRestablecimiento(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error!.Codigo.Should().Be(codigoEsperado,
            "la capacidad universal de lectura no restablece nada: hace falta la concesión explícita por Tenant");
    }

    // ── PD-A3, commit 4: las tres condiciones de Aprovisionamiento ─────────

    [Fact]
    public async Task Aprovisionamiento_deja_pasar_un_comando_marcado_dentro_del_tenant_objetivo()
    {
        var tenantObjetivo = Guid.NewGuid();
        var sesion = SesionCon(CapacidadPrivilegio.Aprovisionamiento, tenantObjetivo);
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAprovisionamiento, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(
            new FalsoComandoDeAprovisionamiento(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Aprovisionamiento_bloquea_un_comando_no_marcado()
    {
        var tenantObjetivo = Guid.NewGuid();
        var sesion = SesionCon(CapacidadPrivilegio.Aprovisionamiento, tenantObjetivo);
        var behavior = new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(tenantObjetivo));

        var resultado = await behavior.Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.ComandoFueraDelAprovisionamiento",
            "un comando fuera de la lista explícita no se beneficia de la escritura acotada, aunque el " +
            "resto de condiciones se cumplan");
    }

    [Fact]
    public async Task Aprovisionamiento_bloquea_un_comando_marcado_fuera_del_tenant_objetivo()
    {
        var tenantObjetivo = Guid.NewGuid();
        var otroTenant = Guid.NewGuid();
        var sesion = SesionCon(CapacidadPrivilegio.Aprovisionamiento, tenantObjetivo);
        var behavior = new AutorizacionEscrituraBehavior<FalsoComandoDeAprovisionamiento, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(sesion), new TenantActualFalso(otroTenant));

        var resultado = await behavior.Handle(
            new FalsoComandoDeAprovisionamiento(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.AprovisionamientoFueraDelTenantObjetivo",
            "aunque el comando esté marcado, la sesión de aprovisionamiento no puede escribir fuera del " +
            "tenant que la ampara — ni siquiera en el tenant donde el técnico esté navegando de más");
    }

    [Fact]
    public async Task Una_sesion_privilegiada_no_bloquea_las_queries()
    {
        // El soporte es de solo LECTURA, no de nada: si esto bloqueara, la
        // capacidad SoporteLectura no serviría para lo único que existe.
        var behavior = new AutorizacionEscrituraBehavior<FalsaQuery, string>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"),
            new SesionPrivilegiadaActualFalsa(SesionCon(CapacidadPrivilegio.SoporteLectura)), SinTenant);

        var resultado = await behavior.Handle(new FalsaQuery(), _ => Task.FromResult("ok"), CancellationToken.None);

        resultado.Should().Be("ok");
    }

    // ── REC-067: el punto de mutación no puede confiar en la memo de circuito ──

    /// <summary>
    /// El ataque del handoff HO-067-01: una sesión de soporte válida al abrir
    /// el circuito, pero su concesión se revoca a mitad de circuito —antes de
    /// la SEGUNDA escritura, no de la primera—. Si el behavior reutilizara el
    /// resultado que vio en la primera escritura (como hacía antes de
    /// REC-067), la segunda seguiría denegando con el código de "hay sesión
    /// privilegiada" aunque esa sesión ya no exista. Revalidando fresco, la
    /// segunda escritura ve que la sesión ya no resuelve y cae al camino de
    /// rol de siempre — que deniega igual, pero por el motivo correcto: no hay
    /// sesión privilegiada que lo impida, es que un plano 3 no tiene rol de
    /// negocio (mismo resultado final, procedencia distinta, y es esa
    /// procedencia la que hay que revalidar antes de que una escritura de
    /// Aprovisionamiento dependa de esta misma comprobación).
    /// </summary>
    [Fact]
    public async Task Revoca_la_concesion_entre_dos_escrituras_del_mismo_circuito_y_la_segunda_revalida_fresca()
    {
        var resolutor = new SesionPrivilegiadaConMemoDeCircuito(SesionCon(CapacidadPrivilegio.SoporteLectura));
        var currentUser = new CurrentUserServiceFalso(Guid.NewGuid(), null);

        var primeraEscritura = await new AutorizacionEscrituraBehavior<FalsoCommand, Result>(currentUser, resolutor, SinTenant)
            .Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        primeraEscritura.Error.Codigo.Should().Be("Autorizacion.SesionPrivilegiadaSoloLectura");

        resolutor.Revocar();

        var segundaEscritura = await new AutorizacionEscrituraBehavior<FalsoCommand, Result>(currentUser, resolutor, SinTenant)
            .Handle(new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        segundaEscritura.EsFallido.Should().BeTrue();
        segundaEscritura.Error.Codigo.Should().Be(
            "Autorizacion.SoloLectura",
            "tras revocar, RevalidarAsync debe ver que ya no hay sesión — si el behavior usara el " +
            "resultado memoizado de ObtenerAsync, seguiría devolviendo Autorizacion.SesionPrivilegiadaSoloLectura");
    }

    [Fact]
    public async Task Sin_sesion_privilegiada_el_rol_sigue_mandando()
    {
        // Guarda de no regresión: la comprobación nueva no puede cambiar el
        // camino de los usuarios normales, que son todos los de hoy.
        var behavior = new AutorizacionEscrituraBehavior<FalsoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"), SinSesionPrivilegiada, SinTenant);

        var resultado = await behavior.Handle(
            new FalsoCommand(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    // Las escrituras que ofrecen las fichas 360 de Centro y de Empresa (y la pantalla de detección de
    // Trabajadores a la que enlaza Empresa 360). La interfaz las oculta al rol Consulta con SoloConEscritura,
    // pero ocultar no autoriza: quien deniega es este behavior, y aquí se prueba con el tipo real de cada
    // Command, no con un doble. Si alguno dejara de ser ICommand o pasara a IComandoDeAutoservicio, su caso
    // se pone en rojo.
    //
    // Los nueve últimos son las escrituras propias del Centro (su ficha, sus canales de gestión documental,
    // su agenda de contactos y la baja en lote que ofrece el listado de Centros). Su segunda barrera es el
    // alcance de gestión del handler, que el rol Cliente no pasa; la primera, para el rol Consulta y para
    // el rol Cliente por igual, es esta.
    public static TheoryData<object> EscriturasDeLasFichas360 =>
    [
        new CrearAsignacionCommand(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 10, 9)),
        new CrearAsignacionesCommand([Guid.NewGuid()], [Guid.NewGuid()], new DateOnly(2026, 10, 9)),
        new DarDeBajaAsignacionesCommand([Guid.NewGuid()], new DateOnly(2026, 10, 9)),
        new EnviarReclamacionCommand(Guid.NewGuid(), [Guid.NewGuid()]),
        new EnviarReclamacionEmpresaCommand(Guid.NewGuid(), [Guid.NewGuid()]),
        new EnviarReclamacionEmpresaEmpleadoraCommand(Guid.NewGuid(), Guid.NewGuid(), [Guid.NewGuid()]),
        new CrearDocumentoCommand(Guid.NewGuid(), null, null, null, null, Guid.NewGuid(), new DateOnly(2026, 10, 9), null, null, null),
        new CrearVisitaCommand(Guid.NewGuid(), new DateOnly(2026, 10, 9), new DateOnly(2026, 10, 9), [Guid.NewGuid()], null),
        new GuardarSelloEmpresaCommand(Guid.NewGuid(), [1, 2, 3]),
        new ResolverDeteccionNuevoCommand(Guid.NewGuid(), true),
        new ResolverDeteccionAusenteCommand(Guid.NewGuid(), true),
        new EditarCentroCommand(Guid.NewGuid(), "Planta de Getafe", null, null, null, null),
        new EliminarCentroCommand(Guid.NewGuid()),
        new EliminarCentrosCommand([Guid.NewGuid()]),
        new CrearCanalGestionCommand(Guid.NewGuid(), TipoCanalGestion.Email, "Envío de documentación", null, null, null, null, "cae@ejemplo.test", null, null),
        new EditarCanalGestionCommand(Guid.NewGuid(), "Envío de documentación", null, null, "cae@ejemplo.test", null, null),
        new EliminarCanalGestionCommand(Guid.NewGuid()),
        new MarcarCanalGestionPrincipalCommand(Guid.NewGuid()),
        new GuardarContactoAgendaCommand(
            TipoPropietarioAgenda.Centro, Guid.NewGuid(), null, "Marta Ruiz", "marta@ejemplo.test", null, null, null, false, false, false, [], []),
        new EliminarContactoAgendaCommand(TipoPropietarioAgenda.Centro, Guid.NewGuid(), Guid.NewGuid()),
        new FijarNotaContactoAgendaCommand(TipoPropietarioAgenda.Centro, Guid.NewGuid(), Guid.NewGuid(), "Llamar antes de las 11"),
    ];

    [Theory]
    [MemberData(nameof(EscriturasDeLasFichas360))]
    public async Task Las_escrituras_de_las_fichas_360_se_deniegan_al_rol_Consulta_sin_llegar_al_handler(object comando)
    {
        var (resultado, siguienteFueLlamado) = await PasarPorElBehaviorAsync(comando, "Consulta");

        siguienteFueLlamado.Should().BeFalse();
        resultado!.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.SoloLectura");
    }

    // El rol Cliente es el usuario de portal de un Cliente empresarial: ve el estado de sus Centros
    // (por eso el alcance de LECTURA se los devuelve), pero no escribe en ellos.
    [Theory]
    [MemberData(nameof(EscriturasDeLasFichas360))]
    public async Task Las_escrituras_de_las_fichas_360_se_deniegan_al_rol_Cliente_sin_llegar_al_handler(object comando)
    {
        var (resultado, siguienteFueLlamado) = await PasarPorElBehaviorAsync(comando, "Cliente");

        siguienteFueLlamado.Should().BeFalse();
        resultado!.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Autorizacion.SoloLectura");
    }

    // Control positivo: el mismo recorrido, con un rol de escritura, sí llega al handler. Sin él, un
    // ayudante que nunca llamara al siguiente daría verde arriba por el motivo equivocado.
    [Theory]
    [MemberData(nameof(EscriturasDeLasFichas360))]
    public async Task Las_escrituras_de_las_fichas_360_llegan_al_handler_con_un_rol_de_escritura(object comando)
    {
        var (_, siguienteFueLlamado) = await PasarPorElBehaviorAsync(comando, "GestorCae");

        siguienteFueLlamado.Should().BeTrue();
    }

    private static Task<(Result? Resultado, bool SiguienteFueLlamado)> PasarPorElBehaviorAsync(object comando, string rol)
    {
        var respuesta = comando.GetType().GetInterfaces()
            .Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>))
            .GetGenericArguments()[0];
        var metodo = typeof(AutorizacionEscrituraBehaviorTests)
            .GetMethod(nameof(PasarPorElBehaviorTipadoAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(comando.GetType(), respuesta);
        return (Task<(Result?, bool)>)metodo.Invoke(null, [comando, rol])!;
    }

    private static async Task<(Result? Resultado, bool SiguienteFueLlamado)> PasarPorElBehaviorTipadoAsync<TComando, TRespuesta>(
        TComando comando, string rol)
        where TComando : IRequest<TRespuesta>
        where TRespuesta : Result
    {
        var behavior = new AutorizacionEscrituraBehavior<TComando, TRespuesta>(
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), SinSesionPrivilegiada, SinTenant);
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(comando, _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult<TRespuesta>(null!);
        }, CancellationToken.None);

        return (resultado, siguienteFueLlamado);
    }

    private static SesionPrivilegiadaActiva SesionCon(CapacidadPrivilegio capacidad, Guid? tenantObjetivoId = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), tenantObjetivoId ?? Guid.NewGuid(), capacidad, null);

    private static readonly ISesionPrivilegiadaActual SinSesionPrivilegiada =
        new SesionPrivilegiadaActualFalsa(null);

    private static readonly ITenantActual SinTenant = new TenantActualFalso(null);

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class SesionPrivilegiadaActualFalsa(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(sesion);

        // El behavior de escritura consulta este método, no ObtenerAsync — ver
        // Revoca_la_concesion_entre_dos_escrituras_del_mismo_circuito_y_la_segunda_revalida_fresca.
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(sesion);
    }

    /// <summary>
    /// Doble que distingue las dos vías del REC-067: <c>ObtenerAsync</c> se
    /// queda congelado en la sesión vista la primera vez —simula el ámbito de
    /// DI compartido por un circuito de Blazor Server, donde memoiza— y
    /// <c>RevalidarAsync</c> lee siempre el estado "real" actual, que el test
    /// muta entre dos escrituras llamando a <see cref="Revocar"/>. Si el
    /// behavior usara <c>ObtenerAsync</c> en vez de <c>RevalidarAsync</c>, la
    /// segunda escritura seguiría viendo la sesión ya revocada.
    /// </summary>
    private sealed class SesionPrivilegiadaConMemoDeCircuito(SesionPrivilegiadaActiva sesionInicial) : ISesionPrivilegiadaActual
    {
        private readonly SesionPrivilegiadaActiva? _memoDeLectura = sesionInicial;
        private SesionPrivilegiadaActiva? _estadoReal = sesionInicial;

        public void Revocar() => _estadoReal = null;

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_memoDeLectura);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_estadoReal);
    }
}
