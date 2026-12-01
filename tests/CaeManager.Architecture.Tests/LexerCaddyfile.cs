// Puerto a C# del lexer del Caddyfile de Caddy v2.11.4 y de su sustitución de variables
// de entorno:
//   https://github.com/caddyserver/caddy/blob/v2.11.4/caddyconfig/caddyfile/lexer.go
//   https://github.com/caddyserver/caddy/blob/v2.11.4/caddyconfig/caddyfile/parse.go (replaceEnvVars)
//
// Copyright 2015 Matthew Holt and The Caddy Authors
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//
// Modificado en 2026-12: traducido de Go a C# para el trinquete
// SupuestosDelProxyDeBordeTests. ArbolCaddyfile, al final, no es código de Caddy: es un
// árbol mínimo de bloques que sigue las reglas de llaves y de fin de directiva de parse.go.

using System.Text;
using System.Text.RegularExpressions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Un token del Caddyfile (<c>Token</c> de lexer.go). <see cref="Comillas"/> es
/// <c>wasQuoted</c>: <c>'\0'</c> sin comillas, <c>'"'</c>, <c>'`'</c> o <c>'&lt;'</c> (heredoc).
/// </summary>
internal sealed record TokenCaddyfile(int Linea, string Texto, char Comillas)
{
    /// <summary><c>NumLineBreaks</c>: el heredoc suma la línea del marcador de apertura y la del de cierre.</summary>
    public int SaltosDeLinea => Texto.Count(c => c == '\n') + (Comillas == '<' ? 2 : 0);
}

/// <summary>
/// El lexer de Caddy 2.11.4, línea por línea del original (<c>next</c> y
/// <c>finalizeHeredoc</c>), con sus mismos mensajes de error. Go lee runas y aquí se leen
/// <c>char</c>: ningún carácter con significado para el lexer queda fuera del plano básico,
/// y <c>char.IsWhiteSpace</c> reconoce el mismo conjunto que <c>unicode.IsSpace</c>.
/// <c>LexerCaddyfileTests</c> lo contrasta con los casos de <c>lexer_test.go</c>.
/// </summary>
internal sealed class LexerCaddyfile
{
    // En Go, $ sin (?m) solo casa al final del texto; en .NET casaría también antes de un \n final.
    private static readonly Regex MarcadorDeHeredoc = new(@"^[A-Za-z0-9_-]+\z");

    private readonly string entrada;
    private int posicion;
    private int linea = 1;
    private int lineasSaltadas;
    private int lineaDelToken;

    private LexerCaddyfile(string entrada)
    {
        this.entrada = entrada;
        // load: descarta la marca de orden de bytes inicial.
        if (entrada.Length > 0 && entrada[0] == '﻿')
            posicion = 1;
    }

    /// <summary><c>Tokenize</c>.</summary>
    public static List<TokenCaddyfile> Tokenizar(string entrada)
    {
        var lexer = new LexerCaddyfile(entrada);
        var tokens = new List<TokenCaddyfile>();
        while (lexer.Siguiente() is { } token)
            tokens.Add(token);
        return tokens;
    }

    /// <summary>
    /// <c>replaceEnvVars</c> de parse.go: Caddy sustituye <c>{$NOMBRE}</c> y
    /// <c>{$NOMBRE:por defecto}</c> en el texto crudo ANTES del lexer, así que también
    /// dentro de comentarios y de comillas. <paramref name="buscar"/> hace de
    /// <c>os.LookupEnv</c>: <c>null</c> es «no definida».
    /// </summary>
    public static string SustituirVariablesDeEntorno(string entrada, Func<string, string?> buscar)
    {
        var offset = 0;
        while (true)
        {
            var begin = entrada.IndexOf("{$", offset, StringComparison.Ordinal);
            if (begin < 0)
                break;
            var end = entrada.IndexOf('}', begin + 2);
            if (end < 0)
                break;

            var envString = entrada[(begin + 2)..end];
            if (envString.Length == 0)
            {
                offset = end + 1;
                continue;
            }

            var envParts = envString.Split(':', 2);
            var envVarValue = buscar(envParts[0]) ?? (envParts.Length == 2 ? envParts[1] : "");
            entrada = entrada[..begin] + envVarValue + entrada[(end + 1)..];
            offset = begin + envVarValue.Length;
        }
        return entrada;
    }

    /// <summary><c>next</c>: el siguiente token, o <c>null</c> al final de la entrada.</summary>
    private TokenCaddyfile? Siguiente()
    {
        var val = new StringBuilder();
        bool comment = false, quoted = false, btQuoted = false, inHeredoc = false, heredocEscaped = false, escaped = false;
        var heredocMarker = "";

        TokenCaddyfile MakeToken(char comillas) => new(lineaDelToken, val.ToString(), comillas);

        while (true)
        {
            if (posicion >= entrada.Length)
            {
                if (val.Length > 0)
                {
                    if (inHeredoc)
                        throw new FormatException($"incomplete heredoc <<{heredocMarker} on line #{linea + lineasSaltadas}, expected ending marker {heredocMarker}");
                    return MakeToken('\0');
                }
                return null;
            }
            var ch = entrada[posicion++];

            // ¿Empieza un heredoc?
            if (!quoted && !btQuoted && !inHeredoc && !heredocEscaped && val.Length > 1 && val[0] == '<' && val[1] == '<')
            {
                // Un espacio: es un token normal, no un heredoc.
                if (ch == ' ')
                    return MakeToken('\0');
                if (ch == '\r')
                    continue;
                if (ch == '\n')
                {
                    if (val.Length == 2)
                        throw new FormatException($"missing opening heredoc marker on line #{linea}; must contain only alphanumeric characters, dashes and underscores; got empty string");
                    if (val[2] == '<')
                        throw new FormatException($"too many '<' for heredoc on line #{linea}; only use two, for example <<END");
                    heredocMarker = val.ToString(2, val.Length - 2);
                    if (!MarcadorDeHeredoc.IsMatch(heredocMarker))
                        throw new FormatException($"heredoc marker on line #{linea} must contain only alphanumeric characters, dashes and underscores; got '{heredocMarker}'");

                    inHeredoc = true;
                    lineasSaltadas++;
                    val.Clear();
                    continue;
                }
                val.Append(ch);
                continue;
            }

            // Dentro del heredoc todo se lee tal cual, hasta el marcador de cierre.
            if (inHeredoc)
            {
                val.Append(ch);
                if (ch == '\n')
                    lineasSaltadas++;
                if (val.Length >= heredocMarker.Length && val.ToString(val.Length - heredocMarker.Length, heredocMarker.Length) == heredocMarker)
                {
                    var final = FinalizarHeredoc(val.ToString(), heredocMarker);
                    val.Clear().Append(final);
                    linea += lineasSaltadas;
                    lineasSaltadas = 0;
                    return MakeToken('<');
                }
                continue;
            }

            if (!escaped && !btQuoted && ch == '\\')
            {
                escaped = true;
                continue;
            }

            if (quoted || btQuoted)
            {
                if (quoted && escaped)
                {
                    // Entre comillas dobles solo se escapan las comillas.
                    if (ch != '"')
                        val.Append('\\');
                    escaped = false;
                }
                else if ((quoted && ch == '"') || (btQuoted && ch == '`'))
                {
                    return MakeToken(ch);
                }
                // El texto entrecomillado puede abarcar varias líneas.
                if (ch == '\n')
                {
                    linea += 1 + lineasSaltadas;
                    lineasSaltadas = 0;
                }
                val.Append(ch);
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                // El retorno de carro se ignora del todo; solo cuenta el \n.
                if (ch == '\r')
                    continue;
                if (ch == '\n')
                {
                    // Un \n escapado encadena argumentos en la línea siguiente.
                    if (escaped)
                    {
                        lineasSaltadas++;
                        escaped = false;
                    }
                    else
                    {
                        linea += 1 + lineasSaltadas;
                        lineasSaltadas = 0;
                    }
                    comment = false;
                }
                if (val.Length > 0)
                    return MakeToken('\0');
                continue;
            }

            // Un comentario solo empieza al principio de un token.
            if (ch == '#' && val.Length == 0)
                comment = true;
            if (comment)
                continue;

            if (val.Length == 0)
            {
                lineaDelToken = linea;
                if (ch == '"')
                {
                    quoted = true;
                    continue;
                }
                if (ch == '`')
                {
                    btQuoted = true;
                    continue;
                }
            }

            if (escaped)
            {
                // Escapar el primer < evita el heredoc.
                if (ch == '<')
                    heredocEscaped = true;
                else
                    val.Append('\\');
                escaped = false;
            }

            val.Append(ch);
        }
    }

    /// <summary><c>finalizeHeredoc</c>: quita a cada línea el sangrado que precede al marcador de cierre.</summary>
    private string FinalizarHeredoc(string stringVal, string marker)
    {
        var lastNewline = stringVal.LastIndexOf('\n');
        var lines = stringVal[..(lastNewline + 1)].Split('\n');
        var paddingToStrip = stringVal[(lastNewline + 1)..(stringVal.Length - marker.Length)];

        var salida = new StringBuilder();
        for (var lineNum = 0; lineNum < lines.Length - 1; lineNum++)
        {
            var lineText = lines[lineNum];
            if (lineText is "" or "\r")
            {
                salida.Append('\n');
                continue;
            }
            if (lineText.IndexOf(paddingToStrip, StringComparison.Ordinal) != 0)
                throw new FormatException($"mismatched leading whitespace in heredoc <<{marker} on line #{linea + lineNum + 1} [{lineText.TrimEnd('\r', '\n')}], expected whitespace [{paddingToStrip}] to match the closing marker");
            salida.Append((lineText[paddingToStrip.Length..] + "\n").Replace("\r", ""));
        }

        if (salida.Length > 0 && salida[^1] == '\n')
            salida.Length--;
        return salida.ToString();
    }
}

/// <summary>Un bloque entre llaves: sus directivas, en orden.</summary>
internal sealed record BloqueCaddyfile(IReadOnlyList<SegmentoCaddyfile> Segmentos);

/// <summary>
/// Una directiva, un matcher o una línea de un subbloque (el <c>Segment</c> de parse.go):
/// sus tokens hasta el fin de línea, sin las llaves, y los subbloques que abre.
/// </summary>
internal sealed record SegmentoCaddyfile(IReadOnlyList<TokenCaddyfile> Tokens, IReadOnlyList<BloqueCaddyfile> Bloques)
{
    /// <summary>Este segmento y todos los de sus subbloques, a cualquier profundidad.</summary>
    public IEnumerable<SegmentoCaddyfile> ConDescendientes() =>
        Bloques.SelectMany(b => b.Segmentos).SelectMany(s => s.ConDescendientes()).Prepend(this);
}

/// <summary>Un bloque de nivel superior: opciones globales (sin claves), snippet <c>(nombre)</c> o sitio.</summary>
internal sealed record BloqueSuperiorCaddyfile(IReadOnlyList<string> Claves, BloqueCaddyfile Cuerpo);

/// <summary>
/// Agrupa los tokens en bloques como parse.go: llave es el token cuyo TEXTO es
/// exactamente <c>{</c> o <c>}</c>, entrecomillado o no (parse.go compara <c>Val()</c>,
/// que es <c>Text</c>, sin mirar <c>wasQuoted</c>), y una directiva acaba donde el token
/// siguiente empieza en otra línea (<c>isNextOnNewLine</c>, que cuenta los saltos de un
/// token entrecomillado o de un heredoc). No expande los <c>import</c>: quedan como
/// directivas.
///
/// <para>
/// Caddy lee las llaves dos veces y no del mismo modo: parse.go cuenta toda llave para
/// cortar las directivas, y después cada directiva recorre su bloque con
/// <c>Dispenser.NextBlock</c>, que no cuenta una llave seguida de otro token en la misma
/// línea (dispenser.go). Por eso aquí una llave seguida de otro token en su línea es un
/// error: en esa posición las dos lecturas de Caddy discrepan y ninguna agrupación
/// coincidiría con las dos. Con esa excepción, y la de lo que Caddy rechaza, agrupa igual
/// que Caddy.
/// </para>
/// </summary>
internal static class ArbolCaddyfile
{
    public static List<BloqueSuperiorCaddyfile> Leer(IReadOnlyList<TokenCaddyfile> tokens)
    {
        var bloques = new List<BloqueSuperiorCaddyfile>();
        var i = 0;
        while (i < tokens.Count)
        {
            // addresses(): las claves hasta la llave; otra línea solo tras una coma final.
            var claves = new List<string>();
            while (tokens[i].Texto != "{")
            {
                if (EmpiezaLinea(tokens, i) && (claves.Count == 0 ? tokens[i].Texto == "import" : !claves[^1].EndsWith(',')))
                    throw new FormatException($"línea {tokens[i].Linea}: un import de nivel superior o un bloque sin llaves, que este árbol no modela");
                claves.Add(tokens[i].Texto);
                if (++i == tokens.Count)
                    throw new FormatException("el Caddyfile acaba sin abrir el bloque de sus últimas claves");
            }
            ExigirFinDeLinea(tokens, ++i);
            bloques.Add(new BloqueSuperiorCaddyfile(claves, LeerBloque(tokens, ref i)));
        }
        return bloques;
    }

    private static BloqueCaddyfile LeerBloque(IReadOnlyList<TokenCaddyfile> tokens, ref int i)
    {
        var segmentos = new List<SegmentoCaddyfile>();
        while (true)
        {
            if (i == tokens.Count)
                throw new FormatException("falta una llave de cierre");
            if (tokens[i].Texto == "}")
            {
                ExigirFinDeLinea(tokens, ++i);
                return new BloqueCaddyfile(segmentos);
            }
            if (tokens[i].Texto == "{")
                throw new FormatException($"línea {tokens[i].Linea}: llave de apertura al principio de una línea (Caddy la rechaza)");

            var propios = new List<TokenCaddyfile> { tokens[i++] };
            var subbloques = new List<BloqueCaddyfile>();
            while (i < tokens.Count && !EmpiezaLinea(tokens, i) && tokens[i].Texto != "}")
            {
                if (tokens[i++].Texto == "{")
                {
                    ExigirFinDeLinea(tokens, i);
                    subbloques.Add(LeerBloque(tokens, ref i));
                }
                else
                {
                    propios.Add(tokens[i - 1]);
                }
            }
            segmentos.Add(new SegmentoCaddyfile(propios, subbloques));
        }
    }

    /// <summary>La llave que acaba de leerse (la anterior a <paramref name="i"/>) tiene que cerrar su línea.</summary>
    private static void ExigirFinDeLinea(IReadOnlyList<TokenCaddyfile> tokens, int i)
    {
        if (i < tokens.Count && !EmpiezaLinea(tokens, i))
            throw new FormatException($"línea {tokens[i - 1].Linea}: una llave seguida de '{tokens[i].Texto}' en la misma línea, que parse.go y Dispenser.NextBlock leen distinto");
    }

    /// <summary><c>isNextOnNewLine</c> entre el token anterior y este (un solo fichero, sin imports).</summary>
    private static bool EmpiezaLinea(IReadOnlyList<TokenCaddyfile> tokens, int i) =>
        i == 0 || tokens[i - 1].Linea + tokens[i - 1].SaltosDeLinea < tokens[i].Linea;
}
