using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// El buzón personal se lee solo como el propio usuario y con un rol de gestión de Comunicaciones: sin usuario en la
/// sesión la lista sale vacía (antes el filtro por propietario se volvía <c>IS NULL</c> y traía los buzones compartidos
/// del Tenant), y sin un rol de <c>AccesoATriage.Roles</c> también, incluido el rol nulo de una Sesión Privilegiada de
/// plataforma. Son datos del propio usuario: no hay nada que recortar por Asignación de Cartera.
/// </summary>
public class ObtenerMensajesBuzonPersonalQueryTests
{
    private static readonly DateTime Fecha = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Gestor = Guid.NewGuid();

    private sealed record Datos(
        IntegracionesQueryContextFalso Integraciones, ComunicacionesQueryContextFalso Comunicaciones,
        Guid MensajePropio, Guid MensajeCompartido, Guid MensajeAjeno);

    private static Datos Escenario()
    {
        var integraciones = new IntegracionesQueryContextFalso();
        var comunicaciones = new ComunicacionesQueryContextFalso();

        var compartido = new ConexionIntegracion("cae@norte.example.invalid", "CAE Norte");
        var propio = new ConexionIntegracion("yo@norte.example.invalid", "Personal propio", gestorPropietarioId: Gestor);
        var ajeno = new ConexionIntegracion("otro@norte.example.invalid", "Personal de otro", gestorPropietarioId: Guid.NewGuid());
        integraciones.ConexionesLista.AddRange([compartido, propio, ajeno]);

        return new Datos(integraciones, comunicaciones,
            Entrante(comunicaciones, "Correo de mi buzón", propio.Id),
            Entrante(comunicaciones, "Correo del buzón compartido", compartido.Id),
            Entrante(comunicaciones, "Correo privado de otro", ajeno.Id));
    }

    private static Guid Entrante(ComunicacionesQueryContextFalso comunicaciones, string asunto, Guid conexionId)
    {
        var conversacion = new Conversacion(asunto);
        conversacion.AsociarConexion(conexionId, $"hilo-{Guid.NewGuid():N}");
        comunicaciones.ListaConversaciones.Add(conversacion);
        var mensaje = new Mensaje(
            conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "alguien@example.invalid", "<p>Hola</p>", Fecha);
        comunicaciones.ListaMensajes.Add(mensaje);
        return mensaje.Id;
    }

    private static Task<IReadOnlyList<MensajeBuzonPersonalDto>> Leer(Datos d, Guid? usuarioId, string? rol) =>
        new ObtenerMensajesBuzonPersonalQueryHandler(
                d.Integraciones, d.Comunicaciones, new ProveedoresPlataformaCaeQueryContextFalso(),
                new CurrentUserServiceFalso(usuarioId, rol), LecturaConVisibilidadPruebas.Sobre(d.Comunicaciones))
            .Handle(new ObtenerMensajesBuzonPersonalQuery(), CancellationToken.None);

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    public async Task Con_un_rol_de_gestion_de_Comunicaciones_ve_solo_su_buzon_personal(string rol)
    {
        var d = Escenario();

        var resultado = await Leer(d, Gestor, rol);

        resultado.Select(m => m.MensajeId).Should().Equal([d.MensajePropio],
            "control del instrumento: ni el buzón compartido ni el personal de otro Gestor CAE entran");
    }

    [Fact]
    public async Task Sin_usuario_en_la_sesion_sale_vacia_y_no_trae_los_buzones_compartidos()
    {
        var d = Escenario();

        var resultado = await Leer(d, usuarioId: null, rol: "GestorCae");

        resultado.Should().BeEmpty(
            "sin usuario el filtro por propietario no puede volverse IS NULL y abrir los buzones sin propietario");
        resultado.Select(m => m.MensajeId).Should().NotContain(d.MensajeCompartido);
    }

    [Theory]
    [InlineData("Cliente")]
    [InlineData("ControlAcceso")]
    [InlineData("AdminPlataforma")]
    [InlineData(null)]
    public async Task Sin_un_rol_de_gestion_de_Comunicaciones_sale_vacia(string? rol)
    {
        var d = Escenario();

        var resultado = await Leer(d, Gestor, rol);

        resultado.Should().BeEmpty(
            "el rol nulo es el de una Sesión Privilegiada: Soporte TALVEG no es Gestor CAE y no abre el buzón personal");
    }
}
