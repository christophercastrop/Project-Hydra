using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Alertas;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Contactos;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El registro de auditoría dice quién cambió qué y cuándo, sin copiar el texto de una conversación ni los datos de
/// contacto de una persona (puntos 2 y 3 del comentario de <c>AuditoriaInterceptor</c>, DEC-9 y DEC-37). Ejecuta el
/// constructor real de registros sobre un <c>ChangeTracker</c> sin conexión, como
/// <see cref="AuditoriaDeDireccionesConCredencialesTests"/>.
/// </summary>
public class AuditoriaDeComunicacionesEnmascaraContenidoTests
{
    private const string Marca = "MARCA-DE-CONTENIDO";

    /// <summary>
    /// Textos de Comunicaciones que se registran tal cual: identificadores técnicos, clasificación y plantillas del
    /// propio Operador CAE. Un texto nuevo se enmascara o se añade aquí con esa misma justificación.
    /// </summary>
    private static readonly HashSet<string> TextosDeGestion =
    [
        "AdjuntoMensaje.TipoContenido", "AdjuntoMensaje.ArchivoUrl",
        "Conversacion.Etiquetas", "Conversacion.HiloExternoId",
        "LecturaVegaAdjunto.Modelo", "LecturaVegaAdjunto.MotivoFallo",
        "MacroRespuesta.Titulo", "MacroRespuesta.CuerpoHtml",
    ];

    public static TheoryData<string, string[]> Entidades() => new()
    {
        { nameof(AlertaCriticaConversacion), [nameof(AlertaCriticaConversacion.TextoDisparador), nameof(AlertaCriticaConversacion.ExpresionDetectada)] },
        { nameof(Conversacion), [nameof(Conversacion.Asunto)] },
        { nameof(NotaInternaConversacion), [nameof(NotaInternaConversacion.Texto)] },
        { nameof(ContactoAgenda), [nameof(ContactoAgenda.Nombre), nameof(ContactoAgenda.Email), nameof(ContactoAgenda.Telefono), nameof(ContactoAgenda.Notas), nameof(ContactoAgenda.Idioma)] },
        { nameof(EntregaResumenVencimientos), [nameof(EntregaResumenVencimientos.HuellaDestinatario)] },
        { nameof(DeteccionTrabajador), [nameof(DeteccionTrabajador.Nombre), nameof(DeteccionTrabajador.Apellidos), nameof(DeteccionTrabajador.Dni)] },
        { nameof(ReclamacionDocumental), [nameof(ReclamacionDocumental.DestinatarioEmail)] },
        { nameof(CanalGestionDocumental), [nameof(CanalGestionDocumental.EmailsDestinatarios), nameof(CanalGestionDocumental.NombreContacto)] },
    };

    [Theory]
    [MemberData(nameof(Entidades))]
    public void El_alta_y_el_borrado_se_registran_sin_copiar_el_contenido(string tipo, string[] propiedades)
    {
        using var alta = CrearContexto();
        alta.Add(Crear(tipo));
        Comprobar(Registro(alta, tipo).DatosDespues!, propiedades);

        using var borrado = CrearContexto();
        var guardada = Crear(tipo);
        borrado.Attach(guardada);
        borrado.Remove(guardada);
        Comprobar(Registro(borrado, tipo).DatosAntes!, propiedades);
    }

    [Fact]
    public void El_telefono_de_una_conversacion_de_WhatsApp_se_registra_enmascarado()
    {
        using var contexto = CrearContexto();
        contexto.Add(Conversacion.CrearWhatsApp("0034600111222", Guid.NewGuid(), null, null));

        var json = Registro(contexto, nameof(Conversacion)).DatosDespues!;

        json.Should().NotContain("0034600111222");
        Comprobar(json, [nameof(Conversacion.TelefonoContacto)]);
    }

    [Fact]
    public void El_identificador_externo_de_un_mensaje_se_registra_enmascarado()
    {
        using var contexto = CrearContexto();
        contexto.Add(new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "34600111222", "x",
            DateTime.UtcNow, "wamid.marca-de-prueba"));

        var json = Registro(contexto, nameof(Mensaje)).DatosDespues!;

        json.Should().NotContain("wamid.marca-de-prueba").And.NotContain("34600111222");
        Comprobar(json, [nameof(Mensaje.MensajeExternoId), nameof(Mensaje.Remitente)]);
    }

    [Fact]
    public void Todo_texto_de_Comunicaciones_se_enmascara_o_consta_como_texto_de_gestion()
    {
        using var contexto = CrearContexto();
        var porTipo = (Dictionary<Type, HashSet<string>>)typeof(AuditoriaInterceptor)
            .GetField("PropiedadesSensiblesPorTipo", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        var textos = contexto.Model.GetEntityTypes()
            .Where(e => e.ClrType.Namespace == typeof(Conversacion).Namespace)
            .SelectMany(e => e.GetProperties()
                .Where(p => p.ClrType == typeof(string) && !p.IsShadowProperty())
                .Select(p => (e.ClrType, p.Name)))
            .Distinct()
            .ToList();

        textos.Should().Contain((typeof(AlertaCriticaConversacion), nameof(AlertaCriticaConversacion.TextoDisparador)), "control: el modelo se recorre");
        textos.Where(t => !Enmascaradas(t.ClrType).Contains(t.Name))
            .Select(t => $"{t.ClrType.Name}.{t.Name}")
            .Should().BeEquivalentTo(TextosDeGestion);

        IReadOnlyCollection<string> Enmascaradas(Type tipo) =>
            porTipo.TryGetValue(tipo, out var declaradas) ? declaradas
            : typeof(IPropiedadesSensiblesAuditoria).IsAssignableFrom(tipo)
                ? ((IPropiedadesSensiblesAuditoria)RuntimeHelpers.GetUninitializedObject(tipo)).PropiedadesSensiblesAuditoria
                : [];
    }

    private static object Crear(string tipo) => tipo switch
    {
        nameof(AlertaCriticaConversacion) => new AlertaCriticaConversacion(
            new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente@ejemplo.com", "<p>x</p>", DateTime.UtcNow),
            Marca, Marca, Guid.NewGuid(), DateTime.UtcNow),
        nameof(Conversacion) => new Conversacion(Marca),
        nameof(EntregaResumenVencimientos) => new EntregaResumenVencimientos(new DateOnly(2026, 12, 24), Marca.PadRight(64, '0')),
        nameof(NotaInternaConversacion) => new NotaInternaConversacion(Guid.NewGuid(), Guid.NewGuid(), Marca, DateTime.UtcNow),
        nameof(ContactoAgenda) => ContactoAgenda.DeEmpresa(
            Guid.NewGuid(), Marca, "marca-de-contenido@ejemplo.com", "600111222", null, Marca),
        nameof(DeteccionTrabajador) => DeteccionTrabajador.Nuevo(Guid.NewGuid(), Guid.NewGuid(), Marca, Marca, "00000000T"),
        nameof(ReclamacionDocumental) => ReclamacionDocumental.ParaCliente(
            Guid.NewGuid(), Guid.NewGuid(), "marca-de-contenido@ejemplo.com", DateTime.UtcNow, [Guid.NewGuid()]),
        nameof(CanalGestionDocumental) => CanalGestionDocumental.PorEmail(
            Guid.NewGuid(), "Entrega de documentación", "marca-de-contenido@ejemplo.com", nombreContacto: Marca),
        _ => throw new ArgumentOutOfRangeException(nameof(tipo), tipo, null),
    };

    private static void Comprobar(string json, string[] propiedades)
    {
        json.ToUpperInvariant().Should().NotContain(Marca);
        using var datos = JsonDocument.Parse(json);
        foreach (var propiedad in propiedades)
            datos.RootElement.GetProperty(propiedad).GetString().Should().Be("***", propiedad);
    }

    private static RegistroAuditoria Registro(CaeManagerDbContext contexto, string tipo)
    {
        var metodo = typeof(AuditoriaInterceptor).GetMethod("ConstruirRegistros", BindingFlags.NonPublic | BindingFlags.Static)!;
        var registros = (List<RegistroAuditoria>)metodo.Invoke(null, [contexto, ActorAuditoria.Normal(Guid.NewGuid())])!;
        return registros.Should().ContainSingle(r => r.EntidadTipo == tipo).Subject;
    }

    private static CaeManagerDbContext CrearContexto() => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x").Options,
        new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
}
