using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.InformacionCentro;

public class GestionCuestionarioInduccionBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    [Fact]
    public async Task Editar_y_simular_exige_la_ultima_revision_incluso_sin_cambiar_el_PDF()
    {
        var centro = await datos.CrearCentroAsync(datos.X, "B10380186", "Planta norte");
        var ahora = DateTime.UtcNow.AddMinutes(-5);
        var hoy = DateOnly.FromDateTime(ahora);
        VersionInformacionCentro.ArchivoPublicado Archivo(char letra) =>
            new($"{datos.X.Id:N}/centro-{letra}.pdf", "centro.pdf", new string(letra, 64));
        var documento = DocumentoInformacionCentro.Publicar(centro, "Instrucciones", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, Archivo('a'), datos.AdministradorX, ahora, hoy);
        await using var db = datos.Runtime(datos.X);
        db.DocumentosInformacionCentro.Add(documento);
        await db.SaveChangesAsync();

        var tenant = new TenantActualAmbiental { TenantId = datos.X.Id };
        var usuario = datos.Administrador(datos.X);
        var permiso = new AutorizacionInbound(usuario);
        var auditoria = new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(datos.AdministradorX));
        var centros = new List<Guid> { centro };
        var cartera = new AlcanceDatosServiceFalso(centroIdsParaGestion: centros);
        var invalidador = new InvalidadorAlcanceInerte();
        var repo = new CuestionariosInduccionCentro(db);
        var guardar = new ConfigurarCuestionarioInduccionCommandHandler(repo, tenant, usuario, auditoria, cartera,
            invalidador, permiso, new TransaccionDeComando(db), db, TimeProvider.System);
        var consultar = new ObtenerCuestionarioInduccionQueryHandler(repo, tenant, usuario, auditoria, cartera,
            invalidador, permiso);
        var inicial = new ObtenerCuestionarioInduccionQuery(documento.Id);
        var vacio = (await consultar.Handle(inicial, default)).Valor;
        vacio.CuestionarioId.Should().BeNull();
        var alta = new ConfigurarCuestionarioInduccionCommand(documento.Id, vacio.VersionInformacionId, null, 80,
            [new PreguntaInduccion("Pregunta", ["Uno", "Dos"], 1)]);
        var id = (await guardar.Handle(alta, default)).Valor;
        var simular = inicial with { Simulacion = new(id, [1]) };
        (await consultar.Handle(simular, default)).Valor.Simulacion!.SuperaMinimo.Should().BeTrue();
        (await consultar.Handle(inicial with { Simulacion = new(id, [2]) }, default)).EsFallido.Should().BeTrue();
        (await guardar.Handle(alta, default)).EsFallido.Should().BeTrue();

        var edicion = alta with { CuestionarioAnteriorId = id, Preguntas = [new PreguntaInduccion("Otra", ["A", "B"], 0)] };
        var segundo = (await guardar.Handle(edicion, default)).Valor;
        (await consultar.Handle(simular, default)).EsFallido.Should().BeTrue();
        (await guardar.Handle(edicion, default)).EsFallido.Should().BeTrue();
        var vista = (await consultar.Handle(inicial with { Simulacion = new(segundo, [1]) }, default)).Valor;
        vista.Revision.Should().Be(2);
        vista.Simulacion!.SuperaMinimo.Should().BeFalse();

        db.SavedChanges += (_, _) => centros.Clear();
        (await guardar.Handle(alta with { CuestionarioAnteriorId = segundo }, default)).EsFallido.Should().BeTrue();
        (await consultar.Handle(inicial, default)).Error.Should().Be(InformacionCentroErrores.DocumentoNoEncontrado);
        centros.Add(centro);
        (await db.Set<CuestionarioInduccionCentro>().CountAsync()).Should().Be(2);
        var actual = await db.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync();
        actual.PublicarVersion(Archivo('b'), "Segunda versión", datos.AdministradorX, DateTime.UtcNow, hoy);
        await db.SaveChangesAsync();
        centros.Add(centro);
        (await consultar.Handle(inicial, default)).Valor.CuestionarioId.Should().BeNull();
        (await guardar.Handle(alta, default)).EsFallido.Should().BeTrue();
        (await consultar.Handle(inicial with { Simulacion = new(segundo, [0]) }, default)).EsFallido.Should().BeTrue();
    }
}
