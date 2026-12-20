using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerFormatosRequeridosCentro;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Empresas.Queries.ObtenerVigenciaEmpresa;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionEmpresa;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionAEmpresaEmpleadora;
using CaeManager.Application.Subcontratas.Queries.ObtenerSupervisionSubcontrata;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Las consultas de pantalla que materializaban entidades: exigencia del Centro y nombres que se enseñan.</summary>
public partial class LecturasTrasUnCambioDeOtroCircuitoTests
{
    [Fact]
    public async Task Formatos_requeridos_del_Centro_siguen_la_exigencia_actual()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().BeNull();

        await CambiarFilaAsync(tipo, incluido: true);

        (await LeerAsync(circuito)).Should().Contain("<li>");

        Task<string?> LeerAsync(CaeManagerDbContext db) =>
            new ObtenerFormatosRequeridosCentroQueryHandler(db, db, Alcance).Handle(new(_centro.Id), default);
    }

    [Fact]
    public async Task Matriz_de_vigencia_de_la_Empresa_sigue_la_exigencia_y_el_nombre_de_la_Delegacion_de_Empresa_actuales()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using (var siembra = CrearContexto())
        {
            var delegacion = new DelegacionEmpresa(_empresa.Id, "Norte");
            siembra.Add(delegacion);
            siembra.Entry(await siembra.Trabajadores.SingleAsync()).Property(t => t.DelegacionEmpresaId).CurrentValue = delegacion.Id;
            await siembra.SaveChangesAsync();
        }
        await using var circuito = CrearContexto();
        var antes = await LeerAsync(circuito);
        antes.Columnas.Should().BeEmpty();
        antes.Filas.Single().DelegacionEmpresaNombre.Should().Be("Norte");

        await CambiarFilaAsync(tipo, incluido: true);
        await using (var otro = CrearContexto())
        {
            (await otro.DelegacionesEmpresa.SingleAsync()).Renombrar("Sur");
            await otro.SaveChangesAsync();
        }

        var despues = await LeerAsync(circuito);
        despues.Columnas.Should().ContainSingle();
        despues.Filas.Single().Celdas.Single().Estado.Should().Be(EstadoCeldaVigencia.Falta);
        despues.Filas.Single().DelegacionEmpresaNombre.Should().Be("Sur");

        Task<VigenciaEmpresaDto> LeerAsync(CaeManagerDbContext db) =>
            new ObtenerVigenciaEmpresaQueryHandler(db, db, db, db, db, db, db, Alcance).Handle(new(_empresa.Id), default);
    }

    [Fact]
    public async Task Reclamacion_por_acceso_incluye_lo_que_el_Centro_pasa_a_exigir_a_la_Empresa()
    {
        var tipo = await SembrarTipoAsync(incluido: false, ambito: AmbitoAplicacion.Empresa);
        var mediador = Doble.De<IMediator>(
            new List<LoteReclamacionClienteDto>(),
            new List<LoteReclamacionEmpresaDto>
            {
                new(_empresa.Id, "Empleadora Uno", null,
                    [new(Guid.NewGuid(), null, null, tipo, "Formación", Hoy.AddDays(-1), EstadoDocumento.Vencido)])
            });
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await LeerAsync(circuito)).Should().ContainSingle().Which.Documentos.Should().ContainSingle();

        // Sin lotes del Cliente empresarial, la reagrupación no llega a usar los servicios que van a null.
        Task<IReadOnlyList<Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro.LoteReclamacionAgrupadoDto>> LeerAsync(CaeManagerDbContext db) =>
            new ObtenerReclamacionPorAccesoQueryHandler(
                    mediador, Alcance, db, db, db, db, Calculo(db),
                    new ReclamacionEmpresaEmpleadoraService(db, db, null!, Alcance, null!, null!, null!, db))
                .Handle(new(_empresa.Id, _centro.Id, [_trabajador.Id]), default);
    }

    [Fact]
    public async Task Supervision_de_una_Subcontrata_sigue_la_exigencia_actual_del_Centro()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        var subcontrata = Guid.NewGuid();
        await using (var siembra = CrearContexto())
        {
            var suyo = Trabajador.DeSubcontrata(subcontrata, "Luis", "Prueba", "87654321X");
            siembra.AddRange(suyo, new Asignacion(suyo.Id, _centro.Id, Hoy.AddMonths(-2)));
            await siembra.SaveChangesAsync();
        }
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Tipos.Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await LeerAsync(circuito)).Tipos.Should().ContainSingle().Which.Exigido.Should().BeTrue();

        async Task<SupervisionCentroDto> LeerAsync(CaeManagerDbContext db) =>
            (await new ObtenerSupervisionSubcontrataQueryHandler(db, db, db, db, db, db, db, Alcance, db)
                .Handle(new(subcontrata), default))!.Centros.Single();
    }

    [Fact]
    public async Task Tipos_de_Documento_de_un_Centro_siguen_su_exigencia_actual()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await LeerAsync(circuito)).Should().ContainSingle();

        Task<IReadOnlyList<TipoDocumentoListaDto>> LeerAsync(CaeManagerDbContext db) =>
            new ObtenerTiposDocumentoQueryHandler(db, db).Handle(new(CentroId: _centro.Id), default);
    }

    [Fact]
    public async Task Listado_de_Documentos_ensena_la_tolerancia_y_el_nombre_de_la_plataforma_actuales_en_cada_Centro()
    {
        var tipo = await SembrarTipoAsync(incluido: true);
        await SembrarEnPlataformaAsync(tipo, Hoy.AddDays(-1));
        await using var circuito = CrearContexto();
        var antes = await LeerAsync(circuito);
        antes.Estado.Should().Be(EstadoDocumento.Vencido);
        antes.PlataformaNombre.Should().Be("Plataforma Uno");

        await CambiarFilaAsync(tipo, incluido: true, toleranciaDias: 10);
        await RenombrarPlataformaAsync();

        var despues = await LeerAsync(circuito);
        despues.Estado.Should().Be(EstadoDocumento.EnTolerancia);
        despues.PlataformaNombre.Should().Be("Plataforma Dos");

        async Task<DocumentoEnCentroListaDto> LeerAsync(CaeManagerDbContext db) =>
            (await ListadoAsync(db, new(null, null, null, ConDestinosEnCentros: true))).Elementos.Single().DestinosEnCentros!.Single();
    }

    [Fact]
    public async Task Listado_de_Documentos_agrupado_ensena_los_nombres_actuales_de_la_plataforma_y_del_Cliente_empresarial()
    {
        var tipo = await SembrarTipoAsync(incluido: true);
        await SembrarEnPlataformaAsync(tipo, Hoy.AddYears(1));
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().Be(("Plataforma Uno", "Cliente Uno", "Cliente Uno"));

        await RenombrarPlataformaAsync();
        await RenombrarClienteEmpresarialAsync();

        (await LeerAsync(circuito)).Should().Be(("Plataforma Dos", "Cliente Dos", "Cliente Dos"));

        async Task<(string Plataforma, string ClienteDeLaFila, string GrupoPorCliente)> LeerAsync(CaeManagerDbContext db)
        {
            var porPlataforma = await ListadoAsync(db, new(null, null, null, AgruparPor: AgrupacionDocumentos.PlataformaCae));
            var porCliente = await ListadoAsync(db, new(null, null, null, AgruparPor: AgrupacionDocumentos.ClienteEmpresarial));
            return (
                ((ResumenDeGrupoDocumental)porPlataforma.ResumenPorGrupo!.Values.Single()).Nombre,
                porPlataforma.Elementos.Single().Grupo!.Acreditacion!.ClienteEmpresarialNombre,
                ((ResumenDeGrupoDocumental)porCliente.ResumenPorGrupo!.Values.Single()).Nombre);
        }
    }

    [Fact]
    public async Task Situacion_de_los_documentos_en_un_Centro_ensena_el_nombre_actual_de_la_plataforma()
    {
        var documento = await SembrarEnPlataformaAsync(await SembrarTipoAsync(incluido: true), Hoy.AddYears(1));
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().Be("Plataforma Uno");

        await RenombrarPlataformaAsync();

        (await LeerAsync(circuito)).Should().Be("Plataforma Dos");

        async Task<string> LeerAsync(CaeManagerDbContext db) =>
            (await new SituacionDocumentosEnCentrosService(db, db, db, db, db, Alcance, Doble.De<ICurrentUserService>())
                .CargarAsync([_centro.Id], [documento], [], [], default)).AcreditacionesEn(_centro.Id, documento)!.Single().NombrePlataforma;
    }

    [Fact]
    public async Task Ficha_del_Documento_ensena_los_nombres_actuales_del_Cliente_empresarial_y_de_la_plataforma()
    {
        var documento = await SembrarEnPlataformaAsync(await SembrarTipoAsync(incluido: true), Hoy.AddYears(1));
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().Be(("Cliente Uno", "Plataforma Uno"));

        await RenombrarPlataformaAsync();
        await RenombrarClienteEmpresarialAsync();

        (await LeerAsync(circuito)).Should().Be(("Cliente Dos", "Plataforma Dos"));

        async Task<(string, string?)> LeerAsync(CaeManagerDbContext db)
        {
            var centro = (await FichaAsync(db, documento, AmbitoAplicacion.Trabajador)).DondeSeExige.Single();
            return (centro.ClienteNombre, centro.PlataformaNombre);
        }
    }

    [Fact]
    public async Task Nombre_de_descarga_de_un_Documento_se_numera_con_los_nombres_de_Tipo_actuales()
    {
        var emision = Hoy.AddMonths(-1);
        var otroTipo = await SembrarTipoAsync(incluido: null);
        await RenombrarTipoAsync(otroTipo, "Aptitud");
        await SembrarDocumentoAsync(Documento.DeTrabajador(_trabajador.Id, otroTipo, emision, VigenciaDocumento.VenceEl(Hoy.AddYears(1))));
        var documento = await SembrarDocumentoAsync(
            Documento.DeTrabajador(_trabajador.Id, await SembrarTipoAsync(incluido: null), emision, VigenciaDocumento.VenceEl(Hoy.AddYears(1))));
        await using (var orden = CrearContexto())
            await orden.Documentos.Where(d => d.Id == documento)
                .ExecuteUpdateAsync(d => d.SetProperty(x => x.CreadoEnUtc, DateTime.UtcNow.AddMinutes(5)));
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().NotContain("_v2");

        // Sin tilde: dos Tipos de Documento de un Tenant no pueden llamarse igual, y la numeración las da por el mismo nombre.
        await RenombrarTipoAsync(otroTipo, "Formacion");

        (await LeerAsync(circuito)).Should().Contain("_v2");

        async Task<string> LeerAsync(CaeManagerDbContext db) =>
            (await new ObtenerDocumentoPorIdQueryHandler(db, db, db, db, db, db, Alcance).Handle(new(documento), default))!.NombreArchivoDescarga;
    }

    [Fact]
    public async Task Evaluacion_de_acceso_bloquea_al_Trabajador_cuando_lo_pendiente_en_la_plataforma_pasa_a_exigirse()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await SembrarAcreditacionAsync(tipo, rechazada: false);
        await using var circuito = CrearContexto();
        // El Centro 360 lee antes las mismas filas en el mismo circuito.
        (await CausasAsync(circuito)).Should().BeEmpty();
        (await LeerAsync(circuito)).Should().BeEmpty("control: excluido, no bloquea");

        await CambiarFilaAsync(tipo, incluido: true, bloqueaAcceso: true);

        (await LeerAsync(circuito)).Should().ContainSingle(r => r.TrabajadorId == _trabajador.Id)
            .Which.Resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma);

        async Task<IReadOnlyList<RequisitoEvaluado>> LeerAsync(CaeManagerDbContext db) =>
            (await new EvaluacionDeAccesoPorCentroService(db, db, db, db, db, Alcance).EvaluarAsync([_centro.Id], default)).Requisitos;
    }

    private static Task<ResultadoPaginado<DocumentoListaDto>> ListadoAsync(CaeManagerDbContext db, ObtenerDocumentosQuery consulta) =>
        new ObtenerDocumentosQueryHandler(db, db, db, db, db, db, db, Alcance, db, db).Handle(consulta, default);

    private async Task<Guid> SembrarEnPlataformaAsync(Guid tipo, DateOnly vence)
    {
        var documento = await SembrarDocumentoAsync(
            Documento.DeTrabajador(_trabajador.Id, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(vence)));
        await using var contexto = CrearContexto();
        var proveedor = new ProveedorPlataformaCae("uno", "Plataforma Uno");
        var canal = CanalGestionDocumental.DePlataforma(_centro.Id, "Principal", proveedor.Id, null, null, null);
        canal.MarcarComoPrincipal();
        contexto.AddRange(proveedor, canal, new AcreditacionDocumentoPlataforma(documento, canal.Id));
        await contexto.SaveChangesAsync();
        return documento;
    }

    private async Task RenombrarPlataformaAsync()
    {
        await using var otro = CrearContexto();
        otro.Entry(await otro.Set<ProveedorPlataformaCae>().SingleAsync()).Property(p => p.Nombre).CurrentValue = "Plataforma Dos";
        await otro.SaveChangesAsync();
    }

    private async Task RenombrarClienteEmpresarialAsync()
    {
        await using var otro = CrearContexto();
        otro.Entry(await otro.Empresas.SingleAsync(e => e.Id == _cliente.Id)).Property(e => e.RazonSocial).CurrentValue = "Cliente Dos";
        await otro.SaveChangesAsync();
    }

    private async Task RenombrarTipoAsync(Guid tipo, string nombre)
    {
        await using var otro = CrearContexto();
        otro.Entry(await otro.TiposDocumento.SingleAsync(t => t.Id == tipo)).Property(t => t.Nombre).CurrentValue = nombre;
        await otro.SaveChangesAsync();
    }
}
