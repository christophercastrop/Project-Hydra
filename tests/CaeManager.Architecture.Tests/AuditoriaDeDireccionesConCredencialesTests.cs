using System.Reflection;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La dirección de acceso a una plataforma en <c>RegistrosAuditoria</c> (punto 17 del comentario de <c>AuditoriaInterceptor</c>):
/// enmascarada si puede llevar un usuario o una contraseña, en claro si está limpia, y decidido valor a valor. Ejecuta el
/// constructor real de registros sobre un <c>ChangeTracker</c> sin conexión, como
/// <see cref="AuditoriaDeEvidenciaInboundEnmascaraDatosDeSaludTests"/>.
/// </summary>
public class AuditoriaDeDireccionesConCredencialesTests
{
    private const string ConUsuarioYClave = "https://usuario-ficticio:clave-ficticia@portal.example/acceso";
    private const string ConClaveEnParametro = "https://portal.example/acceso?password=clave-ficticia";
    private const string Limpia = "https://portal.example/acceso";

    public static TheoryData<string, string> EntidadesYDirecciones()
    {
        var casos = new TheoryData<string, string>();
        foreach (var tipo in Tipos)
        {
            casos.Add(tipo, ConUsuarioYClave);
            casos.Add(tipo, ConClaveEnParametro);
        }
        return casos;
    }

    private static readonly string[] Tipos =
        [nameof(CanalGestionDocumental), nameof(CredencialAccesoEmpresa), nameof(CredencialAccesoSubcontrata), nameof(PlataformaCaeClienteEmpresarial)];

    public static TheoryData<string> Entidades() => new(Tipos);

    [Theory]
    [MemberData(nameof(EntidadesYDirecciones))]
    public void El_alta_y_el_borrado_no_copian_una_direccion_con_credenciales(string tipo, string direccion)
    {
        using var alta = CrearContexto();
        alta.Add(Crear(tipo, direccion));
        var creado = Registro(alta, tipo);
        creado.Accion.Should().Be("Creado", "control positivo: el alta se audita");
        ComprobarEnmascarada(creado.DatosDespues!, tipo);

        using var borrado = CrearContexto();
        var guardada = Crear(tipo, direccion);
        borrado.Attach(guardada);
        borrado.Remove(guardada);
        ComprobarEnmascarada(Registro(borrado, tipo).DatosAntes!, tipo);
    }

    /// <summary>Quien sanea un registro antiguo no puede dejar la clave en «antes», y quien lo estropea no puede dejarla en «después».</summary>
    [Theory]
    [MemberData(nameof(EntidadesYDirecciones))]
    public void Al_modificarla_se_enmascara_solo_el_lado_que_puede_llevar_credenciales(string tipo, string direccion)
    {
        var saneada = Modificar(tipo, direccion, Limpia);
        ComprobarEnmascarada(saneada.DatosAntes!, tipo);
        Direccion(saneada.DatosDespues!, tipo).Should().Be(Limpia);

        var estropeada = Modificar(tipo, Limpia, direccion);
        Direccion(estropeada.DatosAntes!, tipo).Should().Be(Limpia);
        ComprobarEnmascarada(estropeada.DatosDespues!, tipo);
    }

    /// <summary>El cambio queda registrado aunque los dos lados salgan enmascarados.</summary>
    [Theory]
    [MemberData(nameof(Entidades))]
    public void El_cambio_entre_dos_direcciones_con_credenciales_se_registra_con_los_dos_lados_enmascarados(string tipo)
    {
        var registro = Modificar(tipo, ConUsuarioYClave, ConClaveEnParametro);

        ComprobarEnmascarada(registro.DatosAntes!, tipo);
        ComprobarEnmascarada(registro.DatosDespues!, tipo);
    }

    [Theory]
    [MemberData(nameof(Entidades))]
    public void Una_direccion_limpia_se_sigue_registrando(string tipo)
    {
        using var contexto = CrearContexto();
        contexto.Add(Crear(tipo, Limpia));

        Direccion(Registro(contexto, tipo).DatosDespues!, tipo).Should().Be(Limpia);
    }

    private static RegistroAuditoria Modificar(string tipo, string antes, string despues)
    {
        using var contexto = CrearContexto();
        var entidad = Crear(tipo, antes);
        contexto.Attach(entidad);
        contexto.Entry(entidad).Property(Propiedad(tipo)).CurrentValue = despues;
        var registro = Registro(contexto, tipo);
        registro.Accion.Should().Be("Modificado");
        return registro;
    }

    private static object Crear(string tipo, string direccion) => tipo switch
    {
        nameof(CanalGestionDocumental) => CanalGestionDocumental.DePlataforma(Guid.NewGuid(), "Principal", Guid.NewGuid(), direccion, null, null),
        nameof(CredencialAccesoEmpresa) => new CredencialAccesoEmpresa(Guid.NewGuid(), direccion, null, null, null),
        nameof(CredencialAccesoSubcontrata) => new CredencialAccesoSubcontrata(Guid.NewGuid(), direccion, null, null, null),
        nameof(PlataformaCaeClienteEmpresarial) => new PlataformaCaeClienteEmpresarial(Guid.NewGuid(), "Nalanda", direccion, null),
        _ => throw new ArgumentOutOfRangeException(nameof(tipo), tipo, null)
    };

    private static string Propiedad(string tipo) => tipo == nameof(PlataformaCaeClienteEmpresarial)
        ? nameof(PlataformaCaeClienteEmpresarial.UrlPortal)
        : nameof(CanalGestionDocumental.UrlAcceso);

    private static void ComprobarEnmascarada(string json, string tipo)
    {
        json.Should().NotContain("clave-ficticia").And.NotContain("usuario-ficticio");
        Direccion(json, tipo).Should().Be("***");
    }

    private static string? Direccion(string json, string tipo)
    {
        using var datos = JsonDocument.Parse(json);
        return datos.RootElement.GetProperty(Propiedad(tipo)).GetString();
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
