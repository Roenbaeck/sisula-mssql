using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Data.SqlTypes;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.Server;

// Partial so that tests/SqlJsonEmulation.cs can supply the JSON access in a test build, which
// defines SISULA_TEST. A normal build is a single file and behaves exactly as before.
public static partial class SisulaRenderer
{
    // Precompiled directive regexes (caching for performance). This file tracks sisula's core/sisula.js: the same patterns,
    // and the same structure of rendering (RenderScript, RenderContent, DirectiveView), so that both give the same output.
    private static readonly Regex ReForeach = new Regex("^\\s*\\$/\\s*foreach\\s+(\\w+)\\s+in\\s+(.+?)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const string InlineForeachHead = "\\$/\\s*foreach\\s+(\\w+)\\s+in\\s+(.+?)\\s+";
    private const string InlineForeachBody = "(.*?)\\$/\\s*endfor";
    // A line that is an inline foreach: 1 = the indentation and head (2 = variable, 3 = path and clauses), 4 = the body.
    private static readonly Regex ReForeachInline = new Regex("^(\\s*" + InlineForeachHead + ")" + InlineForeachBody + "\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // An inline foreach (groups as above) or an inline if (5 = its head, 6 = its condition and branches) within a line.
    private static readonly Regex ReInlineDirective = new Regex("(" + InlineForeachHead + ")" + InlineForeachBody +
        "|(\\$/\\s*if\\s+)(.*?)\\$/\\s*endif\\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReEndFor = new Regex("^\\s*\\$/\\s*endfor\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReIf = new Regex("^\\s*\\$/\\s*if\\s+(.+?)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReEndIf = new Regex("^\\s*\\$/\\s*endif\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReElse = new Regex("^\\s*\\$/\\s*else\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReElif = new Regex("^\\s*\\$/\\s*elif\\s+(.+?)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // A line guard, "<content> $/ when <condition>": the content (without the spaces before the guard) and the condition.
    private static readonly Regex ReWhen = new Regex("^(.*?)[ \\t]*\\$/[ \\t]*when\\b(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ReHasWhen = new Regex("\\$/\\s*when\\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Fragments: "$/ define <name>" ... "$/ enddefine", and "$/ use <name>" where the lines are wanted.
    private static readonly Regex ReDefineAny = new Regex("^\\s*\\$/\\s*define\\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReDefine = new Regex("^\\s*\\$/\\s*define\\s+(\\w+)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReEndDefine = new Regex("^\\s*\\$/\\s*enddefine\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReUseAny = new Regex("^\\s*\\$/\\s*use\\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReUse = new Regex("^\\s*\\$/\\s*use\\s+(\\w+)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReCommentLine = new Regex("^\\s*\\$-.*$", RegexOptions.Compiled);
    private static readonly Regex ReInlineComment = new Regex("\\$-.*?-\\$", RegexOptions.Compiled);
    // Negation of one term: "not x" or "!x". Binds tighter than and/or; "!=" is a comparison, not a negation.
    private static readonly Regex ReNot = new Regex("^(?:not\\s+|!(?!=)\\s*)(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    // A complete inline if or foreach closes on its own line, so it does not open a block.
    private static readonly Regex ReAnyEndIf = new Regex("\\$/\\s*endif", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReAnyEndFor = new Regex("\\$/\\s*endfor", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // An empty array as JSON_QUERY returns it: the original text, so the brackets may hold whitespace.
    private static readonly Regex ReEmptyArray = new Regex("^\\[\\s*\\]$", RegexOptions.Compiled);
    // The letters and decimal digits of a path, as core/sisula.js has them: a class of the characters of the Basic
    // Multilingual Plane and the surrogate pairs of the others, so that both renderers take the same names.
    // <path-characters> Unicode 17.0, copied from sisula's core/sisula.js by scripts/update-path-characters.ps1
    private const string PathCharacters =
        "[0-9A-Z_a-z\u00aa\u00b5\u00ba\u00c0-\u00d6\u00d8-\u00f6\u00f8-\u02c1\u02c6" +
        "-\u02d1\u02e0-\u02e4\u02ec\u02ee\u0370-\u0374\u0376\u0377\u037a-\u037d\u037f\u0386\u0388-\u038a\u038c\u038e-\u03a1" +
        "\u03a3-\u03f5\u03f7-\u0481\u048a-\u052f\u0531-\u0556\u0559\u0560-\u0588\u05d0-\u05ea\u05ef-\u05f2\u0620-" +
        "\u064a\u0660-\u0669\u066e\u066f\u0671-\u06d3\u06d5\u06e5\u06e6\u06ee-\u06fc\u06ff\u0710\u0712-\u072f\u074d-\u07a5\u07b1" +
        "\u07c0-\u07ea\u07f4\u07f5\u07fa\u0800-\u0815\u081a\u0824\u0828\u0840-\u0858\u0860-\u086a\u0870-\u0887\u0889-\u088f" +
        "\u08a0-\u08c9\u0904-\u0939\u093d\u0950\u0958-\u0961\u0966-\u096f\u0971-\u0980\u0985-\u098c\u098f\u0990\u0993-" +
        "\u09a8\u09aa-\u09b0\u09b2\u09b6-\u09b9\u09bd\u09ce\u09dc\u09dd\u09df-\u09e1\u09e6-\u09f1\u09fc\u0a05-\u0a0a\u0a0f\u0a10" +
        "\u0a13-\u0a28\u0a2a-\u0a30\u0a32\u0a33\u0a35\u0a36\u0a38\u0a39\u0a59-\u0a5c\u0a5e\u0a66-\u0a6f\u0a72-\u0a74\u0a85-" +
        "\u0a8d\u0a8f-\u0a91\u0a93-\u0aa8\u0aaa-\u0ab0\u0ab2\u0ab3\u0ab5-\u0ab9\u0abd\u0ad0\u0ae0\u0ae1\u0ae6-\u0aef\u0af9\u0b05" +
        "-\u0b0c\u0b0f\u0b10\u0b13-\u0b28\u0b2a-\u0b30\u0b32\u0b33\u0b35-\u0b39\u0b3d\u0b5c\u0b5d\u0b5f-\u0b61\u0b66-\u0b6f" +
        "\u0b71\u0b83\u0b85-\u0b8a\u0b8e-\u0b90\u0b92-\u0b95\u0b99\u0b9a\u0b9c\u0b9e\u0b9f\u0ba3\u0ba4\u0ba8-\u0baa\u0bae-\u0bb9" +
        "\u0bd0\u0be6-\u0bef\u0c05-\u0c0c\u0c0e-\u0c10\u0c12-\u0c28\u0c2a-\u0c39\u0c3d\u0c58-\u0c5a\u0c5c\u0c5d\u0c60\u0c61" +
        "\u0c66-\u0c6f\u0c80\u0c85-\u0c8c\u0c8e-\u0c90\u0c92-\u0ca8\u0caa-\u0cb3\u0cb5-\u0cb9\u0cbd\u0cdc-\u0cde\u0ce0" +
        "\u0ce1\u0ce6-\u0cef\u0cf1\u0cf2\u0d04-\u0d0c\u0d0e-\u0d10\u0d12-\u0d3a\u0d3d\u0d4e\u0d54-\u0d56\u0d5f-\u0d61\u0d66" +
        "-\u0d6f\u0d7a-\u0d7f\u0d85-\u0d96\u0d9a-\u0db1\u0db3-\u0dbb\u0dbd\u0dc0-\u0dc6\u0de6-\u0def\u0e01-\u0e30" +
        "\u0e32\u0e33\u0e40-\u0e46\u0e50-\u0e59\u0e81\u0e82\u0e84\u0e86-\u0e8a\u0e8c-\u0ea3\u0ea5\u0ea7-\u0eb0\u0eb2\u0eb3\u0ebd" +
        "\u0ec0-\u0ec4\u0ec6\u0ed0-\u0ed9\u0edc-\u0edf\u0f00\u0f20-\u0f29\u0f40-\u0f47\u0f49-\u0f6c\u0f88-\u0f8c\u1000" +
        "-\u102a\u103f-\u1049\u1050-\u1055\u105a-\u105d\u1061\u1065\u1066\u106e-\u1070\u1075-\u1081\u108e\u1090-\u1099" +
        "\u10a0-\u10c5\u10c7\u10cd\u10d0-\u10fa\u10fc-\u1248\u124a-\u124d\u1250-\u1256\u1258\u125a-\u125d\u1260-\u1288" +
        "\u128a-\u128d\u1290-\u12b0\u12b2-\u12b5\u12b8-\u12be\u12c0\u12c2-\u12c5\u12c8-\u12d6\u12d8-\u1310\u1312-" +
        "\u1315\u1318-\u135a\u1380-\u138f\u13a0-\u13f5\u13f8-\u13fd\u1401-\u166c\u166f-\u167f\u1681-\u169a\u16a0-" +
        "\u16ea\u16f1-\u16f8\u1700-\u1711\u171f-\u1731\u1740-\u1751\u1760-\u176c\u176e-\u1770\u1780-\u17b3\u17d7\u17dc" +
        "\u17e0-\u17e9\u1810-\u1819\u1820-\u1878\u1880-\u1884\u1887-\u18a8\u18aa\u18b0-\u18f5\u1900-\u191e\u1946-" +
        "\u196d\u1970-\u1974\u1980-\u19ab\u19b0-\u19c9\u19d0-\u19d9\u1a00-\u1a16\u1a20-\u1a54\u1a80-\u1a89\u1a90-" +
        "\u1a99\u1aa7\u1b05-\u1b33\u1b45-\u1b4c\u1b50-\u1b59\u1b83-\u1ba0\u1bae-\u1be5\u1c00-\u1c23\u1c40-\u1c49\u1c4d" +
        "-\u1c7d\u1c80-\u1c8a\u1c90-\u1cba\u1cbd-\u1cbf\u1ce9-\u1cec\u1cee-\u1cf3\u1cf5\u1cf6\u1cfa\u1d00-\u1dbf\u1e00" +
        "-\u1f15\u1f18-\u1f1d\u1f20-\u1f45\u1f48-\u1f4d\u1f50-\u1f57\u1f59\u1f5b\u1f5d\u1f5f-\u1f7d\u1f80-\u1fb4\u1fb6" +
        "-\u1fbc\u1fbe\u1fc2-\u1fc4\u1fc6-\u1fcc\u1fd0-\u1fd3\u1fd6-\u1fdb\u1fe0-\u1fec\u1ff2-\u1ff4\u1ff6-\u1ffc" +
        "\u2071\u207f\u2090-\u209c\u2102\u2107\u210a-\u2113\u2115\u2119-\u211d\u2124\u2126\u2128\u212a-\u212d\u212f-\u2139\u213c" +
        "-\u213f\u2145-\u2149\u214e\u2183\u2184\u2c00-\u2ce4\u2ceb-\u2cee\u2cf2\u2cf3\u2d00-\u2d25\u2d27\u2d2d\u2d30-\u2d67" +
        "\u2d6f\u2d80-\u2d96\u2da0-\u2da6\u2da8-\u2dae\u2db0-\u2db6\u2db8-\u2dbe\u2dc0-\u2dc6\u2dc8-\u2dce\u2dd0-" +
        "\u2dd6\u2dd8-\u2dde\u2e2f\u3005\u3006\u3031-\u3035\u303b\u303c\u3041-\u3096\u309d-\u309f\u30a1-\u30fa\u30fc-\u30ff" +
        "\u3105-\u312f\u3131-\u318e\u31a0-\u31bf\u31f0-\u31ff\u3400-\u4dbf\u4e00-\ua48c\ua4d0-\ua4fd\ua500-\ua60c" +
        "\ua610-\ua62b\ua640-\ua66e\ua67f-\ua69d\ua6a0-\ua6e5\ua717-\ua71f\ua722-\ua788\ua78b-\ua7dc\ua7f1-\ua801" +
        "\ua803-\ua805\ua807-\ua80a\ua80c-\ua822\ua840-\ua873\ua882-\ua8b3\ua8d0-\ua8d9\ua8f2-\ua8f7\ua8fb\ua8fd\ua8fe" +
        "\ua900-\ua925\ua930-\ua946\ua960-\ua97c\ua984-\ua9b2\ua9cf-\ua9d9\ua9e0-\ua9e4\ua9e6-\ua9fe\uaa00-\uaa28" +
        "\uaa40-\uaa42\uaa44-\uaa4b\uaa50-\uaa59\uaa60-\uaa76\uaa7a\uaa7e-\uaaaf\uaab1\uaab5\uaab6\uaab9-\uaabd\uaac0\uaac2" +
        "\uaadb-\uaadd\uaae0-\uaaea\uaaf2-\uaaf4\uab01-\uab06\uab09-\uab0e\uab11-\uab16\uab20-\uab26\uab28-\uab2e" +
        "\uab30-\uab5a\uab5c-\uab69\uab70-\uabe2\uabf0-\uabf9\uac00-\ud7a3\ud7b0-\ud7c6\ud7cb-\ud7fb\uf900-\ufa6d" +
        "\ufa70-\ufad9\ufb00-\ufb06\ufb13-\ufb17\ufb1d\ufb1f-\ufb28\ufb2a-\ufb36\ufb38-\ufb3c\ufb3e\ufb40\ufb41\ufb43\ufb44" +
        "\ufb46-\ufbb1\ufbd3-\ufd3d\ufd50-\ufd8f\ufd92-\ufdc7\ufdf0-\ufdfb\ufe70-\ufe74\ufe76-\ufefc\uff10-\uff19" +
        "\uff21-\uff3a\uff41-\uff5a\uff66-\uffbe\uffc2-\uffc7\uffca-\uffcf\uffd2-\uffd7\uffda-\uffdc]|[" +
        "\ud800][\udc00-\udc0b\udc0d-\udc26\udc28-\udc3a\udc3c\udc3d\udc3f-\udc4d\udc50-\udc5d\udc80-\udcfa\ude80" +
        "-\ude9c\udea0-\uded0\udf00-\udf1f\udf2d-\udf40\udf42-\udf49\udf50-\udf75\udf80-\udf9d\udfa0-\udfc3\udfc8" +
        "-\udfcf]|[\ud801][\udc00-\udc9d\udca0-\udca9\udcb0-\udcd3\udcd8-\udcfb\udd00-\udd27\udd30" +
        "-\udd63\udd70-\udd7a\udd7c-\udd8a\udd8c-\udd92\udd94\udd95\udd97-\udda1\udda3-\uddb1\uddb3-\uddb9\uddbb\uddbc" +
        "\uddc0-\uddf3\ude00-\udf36\udf40-\udf55\udf60-\udf67\udf80-\udf85\udf87-\udfb0\udfb2-\udfba]|[" +
        "\ud802][\udc00-\udc05\udc08\udc0a-\udc35\udc37\udc38\udc3c\udc3f-\udc55\udc60-\udc76\udc80-\udc9e\udce0-" +
        "\udcf2\udcf4\udcf5\udd00-\udd15\udd20-\udd39\udd40-\udd59\udd80-\uddb7\uddbe\uddbf\ude00\ude10-\ude13\ude15-\ude17" +
        "\ude19-\ude35\ude60-\ude7c\ude80-\ude9c\udec0-\udec7\udec9-\udee4\udf00-\udf35\udf40-\udf55\udf60-\udf72" +
        "\udf80-\udf91]|[\ud803][\udc00-\udc48\udc80-\udcb2\udcc0-\udcf2\udd00-\udd23\udd30-\udd39" +
        "\udd40-\udd65\udd6f-\udd85\ude80-\udea9\udeb0\udeb1\udec2-\udec7\udf00-\udf1c\udf27\udf30-\udf45\udf70-\udf81" +
        "\udfb0-\udfc4\udfe0-\udff6]|[\ud804][\udc03-\udc37\udc66-\udc6f\udc71\udc72\udc75\udc83-\udcaf" +
        "\udcd0-\udce8\udcf0-\udcf9\udd03-\udd26\udd36-\udd3f\udd44\udd47\udd50-\udd72\udd76\udd83-\uddb2\uddc1-\uddc4" +
        "\uddd0-\uddda\udddc\ude00-\ude11\ude13-\ude2b\ude3f\ude40\ude80-\ude86\ude88\ude8a-\ude8d\ude8f-\ude9d\ude9f-" +
        "\udea8\udeb0-\udede\udef0-\udef9\udf05-\udf0c\udf0f\udf10\udf13-\udf28\udf2a-\udf30\udf32\udf33\udf35-\udf39\udf3d" +
        "\udf50\udf5d-\udf61\udf80-\udf89\udf8b\udf8e\udf90-\udfb5\udfb7\udfd1\udfd3]|[\ud805][\udc00-\udc34" +
        "\udc47-\udc4a\udc50-\udc59\udc5f-\udc61\udc80-\udcaf\udcc4\udcc5\udcc7\udcd0-\udcd9\udd80-\uddae\uddd8-\udddb" +
        "\ude00-\ude2f\ude44\ude50-\ude59\ude80-\udeaa\udeb8\udec0-\udec9\uded0-\udee3\udf00-\udf1a\udf30-\udf39\udf40" +
        "-\udf46]|[\ud806][\udc00-\udc2b\udca0-\udce9\udcff-\udd06\udd09\udd0c-\udd13\udd15\udd16\udd18" +
        "-\udd2f\udd3f\udd41\udd50-\udd59\udda0-\udda7\uddaa-\uddd0\udde1\udde3\ude00\ude0b-\ude32\ude3a\ude50\ude5c-\ude89" +
        "\ude9d\udeb0-\udef8\udfc0-\udfe0\udff0-\udff9]|[\ud807][\udc00-\udc08\udc0a-\udc2e\udc40\udc50" +
        "-\udc59\udc72-\udc8f\udd00-\udd06\udd08\udd09\udd0b-\udd30\udd46\udd50-\udd59\udd60-\udd65\udd67\udd68\udd6a-" +
        "\udd89\udd98\udda0-\udda9\uddb0-\udddb\udde0-\udde9\udee0-\udef2\udf02\udf04-\udf10\udf12-\udf33\udf50-\udf59" +
        "\udfb0]|[\ud808][\udc00-\udf99]|[\ud809][\udc80-\udd43]|[\ud80b]" +
        "[\udf90-\udff0]|[\ud80c\ud80e\ud80f\ud81c-\ud822\ud840-\ud868\ud86a-\ud86d\ud86f-\ud872\ud874-" +
        "\ud879\ud880-\ud883\ud885-\ud88c][\udc00-\udfff]|[\ud80d][\udc00-\udc2f\udc41-\udc46" +
        "\udc60-\udfff]|[\ud810][\udc00-\udffa]|[\ud811][\udc00-\ude46]|[" +
        "\ud818][\udd00-\udd1d\udd30-\udd39]|[\ud81a][\udc00-\ude38\ude40-\ude5e\ude60-\ude69" +
        "\ude70-\udebe\udec0-\udec9\uded0-\udeed\udf00-\udf2f\udf40-\udf43\udf50-\udf59\udf63-\udf77\udf7d-\udf8f" +
        "]|[\ud81b][\udd40-\udd6c\udd70-\udd79\ude40-\ude7f\udea0-\udeb8\udebb-\uded3\udf00-\udf4a" +
        "\udf50\udf93-\udf9f\udfe0\udfe1\udfe3\udff2\udff3]|[\ud823][\udc00-\udcd5\udcff-\udd1e\udd80-\uddf2" +
        "]|[\ud82b][\udff0-\udff3\udff5-\udffb\udffd\udffe]|[\ud82c][\udc00-\udd22\udd32" +
        "\udd50-\udd52\udd55\udd64-\udd67\udd70-\udefb]|[\ud82f][\udc00-\udc6a\udc70-\udc7c\udc80-" +
        "\udc88\udc90-\udc99]|[\ud833][\udcf0-\udcf9]|[\ud835][\udc00-\udc54\udc56-" +
        "\udc9c\udc9e\udc9f\udca2\udca5\udca6\udca9-\udcac\udcae-\udcb9\udcbb\udcbd-\udcc3\udcc5-\udd05\udd07-\udd0a\udd0d-" +
        "\udd14\udd16-\udd1c\udd1e-\udd39\udd3b-\udd3e\udd40-\udd44\udd46\udd4a-\udd50\udd52-\udea5\udea8-\udec0\udec2" +
        "-\udeda\udedc-\udefa\udefc-\udf14\udf16-\udf34\udf36-\udf4e\udf50-\udf6e\udf70-\udf88\udf8a-\udfa8\udfaa" +
        "-\udfc2\udfc4-\udfcb\udfce-\udfff]|[\ud837][\udf00-\udf1e\udf25-\udf2a]|[\ud838" +
        "][\udc30-\udc6d\udd00-\udd2c\udd37-\udd3d\udd40-\udd49\udd4e\ude90-\udead\udec0-\udeeb\udef0-\udef9" +
        "]|[\ud839][\udcd0-\udceb\udcf0-\udcf9\uddd0-\udded\uddf0-\uddfa\udec0-\udede\udee0-\udee2" +
        "\udee4\udee5\udee7-\udeed\udef0-\udef4\udefe\udeff\udfe0-\udfe6\udfe8-\udfeb\udfed\udfee\udff0-\udffe]|[" +
        "\ud83a][\udc00-\udcc4\udd00-\udd43\udd4b\udd50-\udd59]|[\ud83b][\ude00-\ude03\ude05-" +
        "\ude1f\ude21\ude22\ude24\ude27\ude29-\ude32\ude34-\ude37\ude39\ude3b\ude42\ude47\ude49\ude4b\ude4d-\ude4f\ude51\ude52\ude54\ude57" +
        "\ude59\ude5b\ude5d\ude5f\ude61\ude62\ude64\ude67-\ude6a\ude6c-\ude72\ude74-\ude77\ude79-\ude7c\ude7e\ude80-\ude89\ude8b" +
        "-\ude9b\udea1-\udea3\udea5-\udea9\udeab-\udebb]|[\ud83e][\udff0-\udff9]|[\ud869" +
        "][\udc00-\udedf\udf00-\udfff]|[\ud86e][\udc00-\udc1d\udc20-\udfff]|[\ud873" +
        "][\udc00-\udead\udeb0-\udfff]|[\ud87a][\udc00-\udfe0\udff0-\udfff]|[\ud87b" +
        "][\udc00-\ude5d]|[\ud87e][\udc00-\ude1d]|[\ud884][\udc00-\udf4a\udf50" +
        "-\udfff]|[\ud88d][\udc00-\udc79]";
    // </path-characters>
    private const string PathSegment = "(?:" + PathCharacters + ")+(?:\\[[0-9]+\\])?";
    private const string TokenPath = PathSegment + "(?:\\." + PathSegment + ")*(?:\\(\\))?";
    // A conditional token: ${condition ? branch}$ or ${condition ? branch : other branch}$, where a branch is a quoted text or a
    // path. In a condition two adjacent quote-delimited spans also cover a doubled quote inside a string. A closed token with
    // malformed branches is recognized too (and is an error when rendered), but ordinary ${...} text is left alone.
    private const string StringSource = "\"(?:[^\"\\r\\n]|\"\")*\"";
    private const string BranchSource = "(?:" + StringSource + "|" + TokenPath + ")";
    private const string ConditionalSource = "\\$\\{((?:[^\"{}?\\r\\n]|\"[^\"\\r\\n]*\")*)\\?" +
        "(?:[ \\t]*(" + BranchSource + ")[ \\t]*(?::[ \\t]*(" + BranchSource + ")[ \\t]*)?|[^{}\\r\\n]*)\\}\\$";
    private static readonly Regex ReConditional = new Regex(ConditionalSource, RegexOptions.Compiled);
    // The token forms in one pattern, so that a single pass renders them:
    //   $'path'$           a quoted SQL string literal (group 1)
    //   $|path|$           text that is safe on one SQL comment line (group 2)
    //   $path$ or ${path}$ the value as it is (group 3)
    //   ${c ? a : b}$      a conditional token (4 = the condition, 5 and 6 = the branches)
    private static readonly Regex ReToken = new Regex(
        "\\$'(" + TokenPath + ")'\\$" + "|\\$\\|(" + TokenPath + ")\\|\\$" + "|\\$\\{?(" + TokenPath + ")\\}?\\$" + "|" + ConditionalSource,
        RegexOptions.Compiled);

    [SqlFunction(DataAccess = DataAccessKind.Read, SystemDataAccess = SystemDataAccessKind.Read, IsDeterministic = false, IsPrecise = true)]
    public static SqlString fn_sisulate(SqlString template, SqlString bindingsJson)
    {
        if (template.IsNull) return SqlString.Null;
        var ctxJson = bindingsJson.IsNull ? string.Empty : bindingsJson.Value ?? string.Empty;
        return new SqlString(Render(template.Value, ctxJson));
    }

    // The fragments of the template being rendered, by name, and the names of those being used (to refuse a fragment that
    // uses itself). A fragment belongs to one call of fn_sisulate. It is passed along, not kept in a static field, which a
    // SAFE assembly may not write.
    private sealed class Fragments
    {
        public readonly Dictionary<string, string> Defined = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly List<string> InUse = new List<string>();
    }

    // Split outer SQL and /*~ ... ~*/ blocks; without blocks the whole template is a Sisula script. The markers are found on
    // the directive view, so that a marker inside a conditional token is data.
    private static string Render(string tpl, string ctxJson)
    {
        if (string.IsNullOrEmpty(tpl)) return string.Empty;
        var fragments = new Fragments();
        var syntax = tpl.IndexOf("/*~", StringComparison.Ordinal) < 0 ? tpl : DirectiveView(tpl);
        if (syntax.IndexOf("/*~", StringComparison.Ordinal) < 0)
        {
            return RenderScript(tpl, ctxJson, null, fragments);
        }
        return RenderBlocks(tpl, ctxJson, null, syntax, fragments);
    }

    private static string RenderBlocks(string tpl, string ctxJson, Dictionary<string, string> loopVars, string syntax, Fragments fragments)
    {
        if (string.IsNullOrEmpty(tpl)) return string.Empty;
        var sb = new StringBuilder();
        int i = 0;
        while (i < tpl.Length)
        {
            int open = syntax.IndexOf("/*~", i, StringComparison.Ordinal);
            if (open < 0)
            {
                // No more blocks; append rest as literal
                sb.Append(tpl, i, tpl.Length - i);
                break;
            }
            // Append literal text before the block
            if (open > i) sb.Append(tpl, i, open - i);

            // Find matching close with nesting awareness
            int pos = open + 3;
            int depth = 1;
            while (pos < tpl.Length && depth > 0)
            {
                int nextOpen = syntax.IndexOf("/*~", pos, StringComparison.Ordinal);
                int nextClose = syntax.IndexOf("~*/", pos, StringComparison.Ordinal);
                if (nextClose < 0)
                {
                    // Unbalanced; treat remainder as literal
                    sb.Append(tpl, open, tpl.Length - open);
                    return sb.ToString();
                }
                if (nextOpen >= 0 && nextOpen < nextClose)
                {
                    depth++;
                    pos = nextOpen + 3;
                }
                else
                {
                    depth--;
                    pos = nextClose + 3;
                }
            }
            int close = pos - 3; // position of '~*/'
            if (depth == 0)
            {
                sb.Append(RenderScript(tpl.Substring(open + 3, close - (open + 3)), ctxJson, loopVars, fragments));
                i = close + 3;
            }
            else
            {
                // Unbalanced; append rest and stop
                sb.Append(tpl, open, tpl.Length - open);
                i = tpl.Length;
            }
        }
        return sb.ToString();
    }

    // A line opens a block only when the directive is alone on it. "$/ if c A $/ endif" and
    // "$/ foreach x in xs A $/ endfor" close on the same line, so they are inline and must not
    // change the nesting depth while a block's body is being scanned for its end.
    private static bool OpensBlockIf(string line)
    {
        return ReIf.IsMatch(line) && !ReAnyEndIf.IsMatch(line);
    }

    private static bool OpensBlockForeach(string line)
    {
        return ReForeach.IsMatch(line) && !ReAnyEndFor.IsMatch(line);
    }

    // The lines of a script: comments, line guards, fragments, foreach and if blocks, and lines of content.
    private static string RenderScript(string text, string ctxJson, Dictionary<string, string> loopVars, Fragments fragments)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder();
        int pos = 0;

        while (pos < text.Length)
        {
            int lineEnd = text.IndexOf('\n', pos);
            bool hasNewline = lineEnd >= 0;
            int lineStop = hasNewline ? lineEnd : text.Length;
            // Handle CRLF
            int lineStopTrim = lineStop;
            if (lineStopTrim > pos && text[lineStopTrim - 1] == '\r') lineStopTrim--;
            var line = text.Substring(pos, lineStopTrim - pos);
            int nextLine = hasNewline ? (lineEnd + 1) : text.Length;

            if (ReCommentLine.IsMatch(line))
            {
                pos = nextLine;
                continue;
            }

            var syntax = DirectiveView(line);
            if (syntax.IndexOf("$-", StringComparison.Ordinal) >= 0)
            {
                line = StripInlineComments(line, syntax);
                syntax = DirectiveView(line);
            }

            // A line guard keeps its line, without the guard, when the condition holds, and leaves it out, newline and all,
            // when it does not.
            if (ReHasWhen.IsMatch(syntax))
            {
                string guardContent, guardCondition;
                SplitLineGuard(line, syntax, out guardContent, out guardCondition);
                if (!EvalConditionInContext(guardCondition, ctxJson, loopVars))
                {
                    pos = nextLine;
                    continue;
                }
                line = guardContent;
                syntax = DirectiveView(line);
            }

            // "$/ define <name>" ... "$/ enddefine": the lines are kept under the name, not rendered here
            if (ReDefineAny.IsMatch(syntax))
            {
                var mDefine = ReDefine.Match(line);
                if (!mDefine.Success) throw new ArgumentException("Sisula: expected \"$/ define <name>\": " + line.Trim());
                var defineName = mDefine.Groups[1].Value;
                pos = nextLine;
                int defineStart = pos, defineEnd = -1;
                while (pos < text.Length)
                {
                    int nextLineEnd = text.IndexOf('\n', pos);
                    bool nl = nextLineEnd >= 0;
                    int stop = nl ? nextLineEnd : text.Length;
                    int stopTrim = stop;
                    if (stopTrim > pos && text[stopTrim - 1] == '\r') stopTrim--;
                    var innerLine = text.Substring(pos, stopTrim - pos);
                    if (ReDefineAny.IsMatch(innerLine))
                        throw new ArgumentException("Sisula: a fragment is defined inside the fragment \"" + defineName + "\": " + innerLine.Trim());
                    if (ReEndDefine.IsMatch(innerLine))
                    {
                        defineEnd = pos;
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                        break;
                    }
                    pos = nl ? (nextLineEnd + 1) : text.Length;
                }
                if (defineEnd < 0) throw new ArgumentException("Sisula: \"$/ define " + defineName + "\" has no \"$/ enddefine\".");
                fragments.Defined[defineName] = text.Substring(defineStart, defineEnd - defineStart);
                continue;
            }
            if (ReEndDefine.IsMatch(syntax)) throw new ArgumentException("Sisula: \"$/ enddefine\" without \"$/ define\".");
            // "$/ use <name>": the lines of the fragment, rendered here with the variables that are in scope here
            if (ReUseAny.IsMatch(syntax))
            {
                var mUse = ReUse.Match(line);
                if (!mUse.Success) throw new ArgumentException("Sisula: expected \"$/ use <name>\": " + line.Trim());
                var useName = mUse.Groups[1].Value;
                string fragment;
                if (!fragments.Defined.TryGetValue(useName, out fragment))
                    throw new ArgumentException("Sisula: unknown fragment \"" + useName + "\" (a fragment is defined with \"$/ define\" before it is used).");
                if (fragments.InUse.Contains(useName)) throw new ArgumentException("Sisula: the fragment \"" + useName + "\" uses itself.");
                fragments.InUse.Add(useName);
                try
                {
                    sb.Append(RenderScript(fragment, ctxJson, loopVars, fragments));
                }
                finally
                {
                    fragments.InUse.RemoveAt(fragments.InUse.Count - 1);
                }
                pos = nextLine;
                continue;
            }

            var mForInline = ReForeachInline.Match(syntax);
            if (mForInline.Success)
            {
                pos = nextLine;
                sb.Append(RenderInlineForeachMatch(mForInline, line, ctxJson, loopVars));
                if (hasNewline) sb.Append('\n');
                continue;
            }

            var mFor = ReForeach.Match(line);
            if (mFor.Success)
            {
                // Capture body until matching endfor (only $/ endfor closes foreach)
                pos = nextLine;
                var bodyStart = pos;
                int depth = 1;
                while (pos < text.Length && depth > 0)
                {
                    int nextLineEnd = text.IndexOf('\n', pos);
                    bool nl = nextLineEnd >= 0;
                    int stop = nl ? nextLineEnd : text.Length;
                    int stopTrim = stop;
                    if (stopTrim > pos && text[stopTrim - 1] == '\r') stopTrim--;
                    var innerLine = text.Substring(pos, stopTrim - pos);

                    if (OpensBlockForeach(DirectiveView(innerLine))) depth++;
                    else if (ReEndFor.IsMatch(innerLine))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            pos = nl ? (nextLineEnd + 1) : text.Length;
                            break;
                        }
                    }
                    // $/ endif does NOT close foreach

                    if (depth > 0)
                    {
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                    }
                }
                var body = text.Substring(bodyStart, Math.Max(0, pos - bodyStart));

                var varName = mFor.Groups[1].Value;
                var spec = mFor.Groups[2].Value.Trim();
                string path, whereExpr, orderPath; bool orderDesc;
                ParseForeachSpec(spec, out path, out whereExpr, out orderPath, out orderDesc);

                var items = PrepareForeachItems(ctxJson, loopVars, path, whereExpr, orderPath, orderDesc, varName);

                int n = items.Count;
                for (int i = 0; i < n; i++)
                {
                    var childVars = loopVars != null
                        ? new Dictionary<string, string>(loopVars)
                        : new Dictionary<string, string>();
                    childVars[varName] = items[i];
                    // Add per-variable loop metadata (no global LOOP). Key: __LOOP__<varName>
                    childVars["__LOOP__" + varName] = string.Format("{{\"index\":{0},\"count\":{1},\"first\":{2},\"last\":{3}}}",
                        i, n, (i == 0 ? "true" : "false"), (i == n - 1 ? "true" : "false"));
                    sb.Append(RenderScript(body, ctxJson, childVars, fragments));
                }
                continue;
            }

            // A standalone endfor or endif (the end of a body that has been rendered) is swallowed
            if (ReEndFor.IsMatch(line) || ReEndIf.IsMatch(line))
            {
                pos = nextLine;
                continue;
            }

            if (OpensBlockIf(syntax))
            {
                var mIf = ReIf.Match(line);
                // Capture body until matching endif (only $/ endif closes if)
                pos = nextLine;
                var bodyStart = pos;
                int depth = 1;
                bool elseFound = false;
                int trueBodyEnd = -1;
                int elseBodyStart = -1;
                int endIfStart = -1;
                var elifConditions = new List<string>();
                var elifStarts = new List<int>();
                var elifEnds = new List<int>();
                while (pos < text.Length && depth > 0)
                {
                    int nextLineEnd = text.IndexOf('\n', pos);
                    bool nl = nextLineEnd >= 0;
                    int stop = nl ? nextLineEnd : text.Length;
                    int stopTrim = stop;
                    if (stopTrim > pos && text[stopTrim - 1] == '\r') stopTrim--;
                    var innerLine = text.Substring(pos, stopTrim - pos);

                    if (OpensBlockIf(DirectiveView(innerLine))) depth++;
                    else if (depth == 1 && ReElif.IsMatch(innerLine))
                    {
                        if (elseFound) throw new ArgumentException("Sisula: \"$/ elif\" after \"$/ else\": " + innerLine.Trim());
                        if (elifConditions.Count > 0) elifEnds[elifEnds.Count - 1] = pos;
                        else trueBodyEnd = pos;
                        var elifCondition = ReElif.Match(innerLine).Groups[1].Value.Trim();
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                        elifConditions.Add(elifCondition);
                        elifStarts.Add(pos);
                        elifEnds.Add(-1);
                        continue;
                    }
                    else if (depth == 1 && ReElse.IsMatch(innerLine))
                    {
                        elseFound = true;
                        if (elifConditions.Count == 0) trueBodyEnd = pos;
                        else if (elifEnds[elifEnds.Count - 1] < 0) elifEnds[elifEnds.Count - 1] = pos;
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                        elseBodyStart = pos;
                        continue;
                    }
                    else if (ReEndIf.IsMatch(innerLine))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            endIfStart = pos;
                            pos = nl ? (nextLineEnd + 1) : text.Length;
                            break;
                        }
                    }
                    // $/ endfor does NOT close if

                    if (depth > 0)
                    {
                        pos = nl ? (nextLineEnd + 1) : text.Length;
                    }
                }
                if (endIfStart < 0) endIfStart = pos;
                if (elifEnds.Count > 0 && elifEnds[elifEnds.Count - 1] < 0) elifEnds[elifEnds.Count - 1] = endIfStart;
                if (!elseFound && elifConditions.Count == 0) trueBodyEnd = endIfStart;
                else if (trueBodyEnd < 0) trueBodyEnd = endIfStart;

                var trueBody = text.Substring(bodyStart, Math.Max(0, trueBodyEnd - bodyStart));
                var elseBody = string.Empty;
                if (elseFound && elseBodyStart >= 0)
                {
                    elseBody = text.Substring(elseBodyStart, Math.Max(0, endIfStart - elseBodyStart));
                }

                // The conditions are tested in order, and the first that holds decides (loop variables are in scope)
                var condition = mIf.Groups[1].Value.Trim();
                string branchBody = null;
                if (EvalConditionInContext(condition, ctxJson, loopVars)) branchBody = trueBody;
                for (int e = 0; branchBody == null && e < elifConditions.Count; e++)
                {
                    if (EvalConditionInContext(elifConditions[e], ctxJson, loopVars))
                        branchBody = text.Substring(elifStarts[e], Math.Max(0, elifEnds[e] - elifStarts[e]));
                }
                if (branchBody == null) branchBody = elseBody;
                if (!string.IsNullOrEmpty(branchBody))
                {
                    sb.Append(RenderScript(branchBody, ctxJson, loopVars, fragments));
                }
                continue;
            }

            // A line of content: its inline directives and tokens
            sb.Append(RenderContent(line, ctxJson, loopVars, true));
            if (hasNewline) sb.Append('\n');
            pos = nextLine;
        }

        return sb.ToString();
    }

    private static void ParseForeachSpec(string spec, out string path, out string whereExpr, out string orderPath, out bool orderDesc)
    {
        whereExpr = null; orderPath = null; orderDesc = false; path = spec;
        if (string.IsNullOrEmpty(spec)) { path = string.Empty; return; }
        // Find ORDER BY (last occurrence) and WHERE (before it)
        var specLower = spec.ToLowerInvariant();
        int obIdx = specLower.LastIndexOf(" order by ", StringComparison.Ordinal);
        string left = spec; string right = null;
        if (obIdx >= 0)
        {
            left = spec.Substring(0, obIdx).TrimEnd();
            right = spec.Substring(obIdx + 10).Trim(); // after ' order by '
            if (!string.IsNullOrEmpty(right))
            {
                var parts = right.Split(new char[] {' '}, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    orderPath = parts[0];
                    if (parts.Length > 1) { orderDesc = parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase); }
                }
            }
        }
        int wIdx = left.ToLowerInvariant().LastIndexOf(" where ", StringComparison.Ordinal);
        if (wIdx >= 0)
        {
            path = left.Substring(0, wIdx).TrimEnd();
            whereExpr = left.Substring(wIdx + 7).Trim(); // after ' where '
        }
        else
        {
            path = left.Trim();
        }
    }

    private static List<string> PrepareForeachItems(string ctxJson, Dictionary<string, string> loopVars,
        string path, string whereExpr, string orderPath, bool orderDesc, string varName)
    {
        var items = new List<string>(EnumerateJsonArray(ctxJson, path, loopVars));
        if (!string.IsNullOrEmpty(whereExpr))
        {
            var filtered = new List<string>(items.Count);
            foreach (var it in items)
            {
                if (EvalConditionOnItem(it, varName, whereExpr, loopVars)) filtered.Add(it);
            }
            items = filtered;
        }
        if (!string.IsNullOrEmpty(orderPath))
        {
            items.Sort((a, b) =>
            {
                var ka = GetOrderKey(a, varName, orderPath);
                var kb = GetOrderKey(b, varName, orderPath);
                int cmp;
                double da, db;
                if (ka == null && kb == null) cmp = 0;
                else if (ka == null) cmp = 1;
                else if (kb == null) cmp = -1;
                else if (TryParseDoubleInvariant(ka, out da) && TryParseDoubleInvariant(kb, out db)) cmp = da.CompareTo(db);
                else cmp = string.Compare(ka, kb, StringComparison.OrdinalIgnoreCase);
                return orderDesc ? -cmp : cmp;
            });
        }
        return items;
    }

    // Reusable: evaluate a simple boolean expression on an item (for foreach where; later for if)
    private static bool EvalConditionOnItem(string itemJson, string varName, string expr, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrWhiteSpace(expr)) return true;
        expr = expr.Trim();

        // Handle "or" operator (lowest precedence)
        var orParts = SplitByLogicalOperator(expr, "or");
        if (orParts.Count > 1)
        {
            foreach (var part in orParts)
            {
                if (EvalConditionOnItem(itemJson, varName, part.Trim(), loopVars))
                    return true;
            }
            return false;
        }

        // Handle "and" operator (higher precedence)
        var andParts = SplitByLogicalOperator(expr, "and");
        if (andParts.Count > 1)
        {
            foreach (var part in andParts)
            {
                if (!EvalConditionOnItem(itemJson, varName, part.Trim(), loopVars))
                    return false;
            }
            return true;
        }

        // Negation of the single term that follows: "not x" or "!x"
        var mNotItem = ReNot.Match(expr);
        if (mNotItem.Success) return !EvalConditionOnItem(itemJson, varName, mNotItem.Groups[1].Value.Trim(), loopVars);

        // Function call: contains(x,'y'), startswith(x,'y'), endswith(x,'y')
        var mFunc = Regex.Match(expr, @"^(\w+)\s*\((.*)\)$", RegexOptions.Singleline);
        if (mFunc.Success)
        {
            var fname = mFunc.Groups[1].Value.ToLowerInvariant();
            var argSpan = mFunc.Groups[2].Value;
            var args = SplitArgs(argSpan);
            if (args.Length >= 2)
            {
                var left = ResolveOperand(args[0], itemJson, varName, loopVars);
                var right = ResolveOperand(args[1], itemJson, varName, loopVars);
                var ls = ToStringOrNull(left);
                var rs = ToStringOrNull(right);
                if (ls == null || rs == null) return false;
                switch (fname)
                {
                    case "contains": return ls.IndexOf(rs, StringComparison.OrdinalIgnoreCase) >= 0;
                    case "startswith": return ls.StartsWith(rs, StringComparison.OrdinalIgnoreCase);
                    case "endswith": return ls.EndsWith(rs, StringComparison.OrdinalIgnoreCase);
                }
            }
            return false;
        }

        // Comparison operators: ==, !=, >=, <=, >, <
        string op = null; int idx = -1;
        foreach (var cand in new[] {"==","!=",">=","<=","=",">","<"})
        {
            idx = IndexOfOp(expr, cand);
            if (idx >= 0) { op = cand; break; }
        }
        if (op != null)
        {
            var left = expr.Substring(0, idx).Trim();
            var right = expr.Substring(idx + op.Length).Trim();
            var lv = ResolveOperand(left, itemJson, varName, loopVars);
            var rv = ResolveOperand(right, itemJson, varName, loopVars);
            return CompareOperands(lv, rv, op == "=" ? "==" : op);
        }

        // Only a single path is left at this point. Anything with whitespace outside a literal is an
        // expression this renderer does not understand; failing loudly beats silently evaluating false.
        if (expr.IndexOf('"') < 0 && ContainsWhitespace(expr))
            throw new ArgumentException("Sisula: cannot parse condition: " + expr);

        // Fallback: truthy check on metadata or path (relative to varName)
        var metaCheck = TryResolveLoopMetadata(loopVars, expr, varName);
        if (metaCheck != null) return Truthy(metaCheck);

        var val = ResolvePathValue(expr, itemJson, varName);
        return Truthy(val);
    }

    // Evaluate a condition expression with access to global ctxJson and loopVars (for LOOP.first, etc.)
    private static bool EvalConditionInContext(string expr, string ctxJson, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrWhiteSpace(expr)) return true;
        expr = expr.Trim();

        // Handle "or" operator (lowest precedence)
        var orParts = SplitByLogicalOperator(expr, "or");
        if (orParts.Count > 1)
        {
            foreach (var part in orParts)
            {
                if (EvalConditionInContext(part.Trim(), ctxJson, loopVars))
                    return true;
            }
            return false;
        }

        // Handle "and" operator (higher precedence)
        var andParts = SplitByLogicalOperator(expr, "and");
        if (andParts.Count > 1)
        {
            foreach (var part in andParts)
            {
                if (!EvalConditionInContext(part.Trim(), ctxJson, loopVars))
                    return false;
            }
            return true;
        }

        // Negation of the single term that follows: "not x" or "!x"
        var mNotCtx = ReNot.Match(expr);
        if (mNotCtx.Success) return !EvalConditionInContext(mNotCtx.Groups[1].Value.Trim(), ctxJson, loopVars);

        // If expression references LOOP or another loop var, and loopVars contains it, resolve accordingly.
        // We'll delegate to EvalConditionOnItem by passing the matched itemJson and varName when appropriate.

        // Check for function calls - these need special handling to detect loop variable references in args
        var mFuncCheck = Regex.Match(expr, @"^(\w+)\s*\((.*)\)$", RegexOptions.Singleline);
        if (mFuncCheck.Success)
        {
            // Extract function arguments to check if they reference loop variables
            var argSpan = mFuncCheck.Groups[2].Value;
            // Simple heuristic: if args contain "varName.", treat as loop variable context
            if (loopVars != null)
            {
                foreach (var kvp in loopVars)
                {
                    if (kvp.Key.StartsWith("__LOOP__", StringComparison.Ordinal)) continue;
                    var varName = kvp.Key;
                    // Check if function args reference this loop variable
                    if (argSpan.Contains(varName + ".") || argSpan.Contains(varName + ",") || argSpan.Contains(varName + ")") || argSpan.StartsWith(varName))
                    {
                        // Function references this loop variable - evaluate in that context
                        return EvalConditionOnItem(kvp.Value, varName, expr, loopVars);
                    }
                }
            }
            // No loop variable reference found - evaluate against global context
            return EvalConditionOnItem(ctxJson, string.Empty, expr, loopVars);
        }

        // Simple heuristic: if expr contains an identifier followed by a dot (like LOOP.first),
        // treat the left-most identifier as varName and evaluate against its JSON.
        // Handle method-style metadata: varName.first(), varName.last(), varName.index(), varName.count()
        var mMethod = Regex.Match(expr, "^(\\w+)\\.(first|last|index|count)\\s*\\(\\s*\\)\\s*$", RegexOptions.IgnoreCase);
        if (mMethod.Success)
        {
            var varName = mMethod.Groups[1].Value;
            var method = mMethod.Groups[2].Value.ToLowerInvariant();
            if (loopVars != null && loopVars.ContainsKey("__LOOP__" + varName))
            {
                var meta = loopVars["__LOOP__" + varName];
                switch (method)
                {
                    case "first": return string.Equals(JsonRead(meta, "$.first"), "true", StringComparison.OrdinalIgnoreCase);
                    case "last": return string.Equals(JsonRead(meta, "$.last"), "true", StringComparison.OrdinalIgnoreCase);
                    case "index":
                        double idx; return TryParseDoubleInvariant(JsonRead(meta, "$.index"), out idx) && idx != 0; // non-zero truthiness for index when used in boolean context
                    case "count":
                        double cnt; return TryParseDoubleInvariant(JsonRead(meta, "$.count"), out cnt) && cnt != 0;
                }
            }
            return false;
        }

        // NOTE: property-style access (varName.first) is NOT supported for loop metadata to avoid ambiguity.
        // Only the method form varName.first() / varName.index() / varName.count() / varName.last() is supported.

        // Fallback to original varName.property handling (treat as regular path on the item/global context)
        var m = Regex.Match(expr, "^(\\w+)\\.(.+)$");
        if (m.Success)
        {
            var varName = m.Groups[1].Value;
            var rest = m.Groups[2].Value;
            // Only treat leading identifier as loop variable if actually present (or metadata)
            bool isLoopVar = loopVars != null && (loopVars.ContainsKey(varName) || loopVars.ContainsKey("__LOOP__" + varName));
            if (isLoopVar)
            {
                string itemJson = loopVars[varName];
                return EvalConditionOnItem(itemJson, varName, rest, loopVars);
            }
            // Otherwise evaluate entire expression against global context
        }
        return EvalConditionOnItem(ctxJson, string.Empty, expr, loopVars);
    }


    private static string GetOrderKey(string itemJson, string varName, string orderPath)
    {
        if (string.IsNullOrEmpty(orderPath)) return null;
        string inner;
        if (orderPath.StartsWith(varName + ".", StringComparison.Ordinal)) inner = orderPath.Substring(varName.Length + 1);
        else if (orderPath.Equals(varName, StringComparison.Ordinal)) inner = string.Empty;
        else inner = orderPath;
    return string.IsNullOrEmpty(inner) ? JsonRead(itemJson, "$") : JsonRead(itemJson, BuildJsonPath(inner));
    }

    private static bool ContainsWhitespace(string s)
    {
        for (int i = 0; i < s.Length; i++) if (char.IsWhiteSpace(s[i])) return true;
        return false;
    }

    private static bool Truthy(string v)
    {
        if (v == null) return false;
        var s = v.Trim();
        if (s.Length == 0) return false;
        if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
        // Numeric zero (including formats like 0.0, 0e0) treated as false
        double num;
        if (TryParseDoubleInvariant(s, out num) && num == 0d) return false;
        if (string.Equals(s, "null", StringComparison.OrdinalIgnoreCase)) return false;
        if (ReEmptyArray.IsMatch(s)) return false; // an empty array
        return true;
    }

    // Helpers for conditions
    private static int IndexOfOp(string expr, string op)
    {
        // Find operator outside quotes. A literal is double-quoted; a single quote is tracked too,
        // so that the scan agrees with the JavaScript implementation on any input.
        bool inSingle = false, inDouble = false;
        for (int i = 0; i <= expr.Length - op.Length; i++)
        {
            var ch = expr[i];
            if (!inSingle && !inDouble && (ch == '\'' || ch == '"'))
            {
                if (ch == '\'') inSingle = true; else inDouble = true;
            }
            else if (inSingle && ch == '\'') inSingle = false;
            else if (inDouble && ch == '"') inDouble = false;
            if (!inSingle && !inDouble && string.Compare(expr, i, op, 0, op.Length, StringComparison.Ordinal) == 0) return i;
        }
        return -1;
    }

    private static string[] SplitArgs(string argList)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        bool inStr = false; char quoteChar = '\0';
        for (int i = 0; i < argList.Length; i++)
        {
            var ch = argList[i];
            if (!inStr && ch == '"')
            {
                inStr = true; quoteChar = ch; sb.Append(ch); continue;
            }
            if (inStr && ch == quoteChar)
            {
                if (i + 1 < argList.Length && argList[i + 1] == quoteChar)
                {
                    sb.Append(ch);
                    sb.Append(argList[i + 1]);
                    i++;
                    continue;
                }
                inStr = false; quoteChar = '\0'; sb.Append(ch); continue;
            }
            if (!inStr && ch == ',') { parts.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(ch);
        }
        if (sb.Length > 0) parts.Add(sb.ToString().Trim());
        return parts.ToArray();
    }

    private static List<string> SplitByLogicalOperator(string expr, string op)
    {
        var parts = new List<string>();
        if (string.IsNullOrEmpty(expr))
        {
            parts.Add(expr);
            return parts;
        }

        bool inStr = false;
        char quoteChar = '\0';
        int lastIndex = 0;
        int i = 0;

        while (i < expr.Length)
        {
            var ch = expr[i];
            
            // Handle string literals
            if (!inStr && ch == '"')
            {
                inStr = true;
                quoteChar = ch;
                i++;
                continue;
            }
            if (inStr && ch == quoteChar)
            {
                // Check for escaped quote
                if (i + 1 < expr.Length && expr[i + 1] == quoteChar)
                {
                    i += 2; // skip escaped quote
                    continue;
                }
                inStr = false;
                quoteChar = '\0';
                i++;
                continue;
            }

            // Look for operator outside strings
            if (!inStr)
            {
                // Check if we're at a word boundary and have the operator
                bool atWordBoundary = (i == 0 || !char.IsLetterOrDigit(expr[i - 1]));
                if (atWordBoundary && i + op.Length <= expr.Length)
                {
                    var candidate = expr.Substring(i, op.Length);
                    if (string.Equals(candidate, op, StringComparison.OrdinalIgnoreCase))
                    {
                        // Check word boundary after operator
                        bool afterWordBoundary = (i + op.Length >= expr.Length || !char.IsLetterOrDigit(expr[i + op.Length]));
                        if (afterWordBoundary)
                        {
                            // Found operator - add part before it
                            parts.Add(expr.Substring(lastIndex, i - lastIndex));
                            lastIndex = i + op.Length;
                            i = lastIndex;
                            continue;
                        }
                    }
                }
            }
            i++;
        }

        // Add remaining part
        parts.Add(expr.Substring(lastIndex));

        // If no operator found, return single part
        if (parts.Count == 1 && parts[0] == expr)
        {
            return parts;
        }

        return parts;
    }

    private static object ResolveOperand(string token, string itemJson, string varName, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        token = token.Trim();
        // String literal in single quotes ('' -> ')
        if (token.Length >= 2)
        {
            if (token[0] == '\'' && token[token.Length - 1] == '\'')
            {
                throw new ArgumentException("Sisula string literals must use double quotes (\"value\").");
            }
            if (token[0] == '"' && token[token.Length - 1] == '"')
            {
                var inner = token.Substring(1, token.Length - 2).Replace("\"\"", "\"");
                return inner;
            }
        }
        // true/false/null
        if (string.Equals(token, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(token, "false", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(token, "null", StringComparison.OrdinalIgnoreCase)) return null;
        // number
        double d;
        if (TryParseDoubleInvariant(token, out d)) return d;
        // Otherwise: metadata or path reference
        var metaVal = TryResolveLoopMetadata(loopVars, token, varName);
        if (metaVal != null)
        {
            return ConvertLoopMetadataValue(metaVal);
        }

        // Otherwise: treat as path relative to varName
        var s = ResolvePathValue(token, itemJson, varName);
        // If path yields numeric, return double
        if (TryParseDoubleInvariant(s, out d)) return d;
        // Booleans from path
        if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(s, "null", StringComparison.OrdinalIgnoreCase)) return null;
        return s;
    }

    private static string ResolvePathValue(string token, string itemJson, string varName)
    {
        if (string.IsNullOrEmpty(varName))
        {
            // Global path
            return JsonRead(itemJson, BuildJsonPath(token));
        }
        string inner;
        if (token.StartsWith(varName + ".", StringComparison.Ordinal)) inner = token.Substring(varName.Length + 1);
        else if (token.Equals(varName, StringComparison.Ordinal)) inner = string.Empty;
        else inner = token;
        // If caller passed method-style like first(), strip parentheses to treat as property when resolving against an item
        if (inner.EndsWith("()", StringComparison.Ordinal)) inner = inner.Substring(0, inner.Length - 2);
        return string.IsNullOrEmpty(inner) ? JsonRead(itemJson, "$") : JsonRead(itemJson, BuildJsonPath(inner));
    }

    private static bool CompareOperands(object lv, object rv, string op)
    {
        // Null handling
        if (lv == null || rv == null)
        {
            switch (op)
            {
                case "==": return lv == null && rv == null;
                case "!=": return !(lv == null && rv == null);
                default: return false; // ordering comparisons with null -> false
            }
        }

        // Numeric compare if both doubles
        if (lv is double && rv is double)
        {
            var ld = (double)lv;
            var rd = (double)rv;
            int c = ld.CompareTo(rd);
            switch (op)
            {
                case "==": return c == 0;
                case "!=": return c != 0;
                case ">": return c > 0;
                case ">=": return c >= 0;
                case "<": return c < 0;
                case "<=": return c <= 0;
            }
        }

        // String compare (case-insensitive)
        var ls = ToStringOrNull(lv) ?? string.Empty;
        var rs = ToStringOrNull(rv) ?? string.Empty;
        int cmp = string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
        switch (op)
        {
            case "==": return cmp == 0;
            case "!=": return cmp != 0;
            case ">": return cmp > 0;
            case ">=": return cmp >= 0;
            case "<": return cmp < 0;
            case "<=": return cmp <= 0;
        }
        return false;
    }

    private static bool TryParseDoubleInvariant(string s, out double d)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d);
    }

    private static string ToStringOrNull(object v)
    {
        if (v == null) return null;
        var ss = v as string; if (ss != null) return ss;
        if (v is bool) { var bb = (bool)v; return bb ? "true" : "false"; }
        if (v is double) { var dd = (double)v; return dd.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        return v.ToString();
    }

    // Structural markers inside a conditional token are data. Directives are matched on this view, and the original text is
    // sliced at the same offsets; the view is never rendered.
    private static string DirectiveView(string text)
    {
        if (text.IndexOf("${", StringComparison.Ordinal) < 0 || text.IndexOf('?') < 0) return text;
        return ReConditional.Replace(text, m => new string('_', m.Length));
    }

    // The line without its inline comments ($- ... -$), found on the directive view, so that one in a literal is text
    private static string StripInlineComments(string line, string syntax)
    {
        if (line == syntax) return ReInlineComment.Replace(line, string.Empty);
        var sb = new StringBuilder();
        int end = 0;
        foreach (Match m in ReInlineComment.Matches(syntax))
        {
            sb.Append(line, end, m.Index - end);
            end = m.Index + m.Length;
        }
        sb.Append(line, end, line.Length - end);
        return sb.ToString();
    }

    // "<content> $/ when <condition>" (found on the directive view of the line, so that a guard written in the literal of a
    // conditional token is text): the content, without the guard and the spaces before it, and the condition. A guard
    // decides on a line of content: a guard without a condition, or on a directive, is an error.
    private static void SplitLineGuard(string line, string syntax, out string content, out string condition)
    {
        var m = ReWhen.Match(syntax);
        int contentLength = m.Groups[1].Length;
        content = line.Substring(0, contentLength);
        condition = line.Substring(line.Length - m.Groups[2].Length).Trim();
        if (condition.Length == 0)
            throw new ArgumentException("Sisula: a line guard \"$/ when\" needs a condition: " + line.Trim());
        var contentSyntax = syntax.Substring(0, contentLength);
        if (OpensBlockIf(contentSyntax) || OpensBlockForeach(contentSyntax) || ReElse.IsMatch(contentSyntax) || ReElif.IsMatch(contentSyntax) ||
            ReEndIf.IsMatch(contentSyntax) || ReEndFor.IsMatch(contentSyntax) || ReDefineAny.IsMatch(contentSyntax) || ReEndDefine.IsMatch(contentSyntax))
            throw new ArgumentException("Sisula: a line guard \"$/ when\" decides on a line of content, not on a directive: " + line.Trim());
    }

    // A line of content: its inline foreach and inline if directives, found on the directive view, and the tokens of the
    // text between them. A completed iteration, and a branch that holds directives, are output, not more template source.
    // With omitBlank, a line that renders to nothing but whitespace, and holds no directive output, renders as nothing.
    private static string RenderContent(string text, string ctxJson, Dictionary<string, string> loopVars, bool omitBlank)
    {
        if (text.IndexOf("$/", StringComparison.Ordinal) < 0)
            return omitBlank && text.Trim().Length == 0 ? string.Empty : RenderInline(text, ctxJson, loopVars);
        var syntax = DirectiveView(text);
        var output = new StringBuilder();
        var pending = new StringBuilder();
        bool directiveOutput = false;
        int end = 0;
        for (var m = ReInlineDirective.Match(syntax); m.Success; m = m.NextMatch())
        {
            pending.Append(text, end, m.Index - end);
            if (m.Groups[1].Success)
            {
                output.Append(RenderInline(pending.ToString(), ctxJson, loopVars)).Append(RenderInlineForeachMatch(m, text, ctxJson, loopVars));
                pending.Length = 0;
                directiveOutput = true;
            }
            else
            {
                var body = text.Substring(m.Index + m.Groups[5].Length, m.Groups[6].Length);
                string condition, whenTrue, whenFalse;
                SplitInlineIfBody(body, out condition, out whenTrue, out whenFalse);
                var branch = (EvalConditionInContext(condition, ctxJson, loopVars) ? whenTrue : whenFalse) ?? string.Empty;
                if (branch.IndexOf("$/", StringComparison.Ordinal) >= 0)
                {
                    output.Append(RenderInline(pending.ToString(), ctxJson, loopVars)).Append(RenderContent(branch, ctxJson, loopVars, false));
                    pending.Length = 0;
                    directiveOutput = true;
                }
                else pending.Append(branch);
            }
            end = m.Index + m.Length;
        }
        pending.Append(text, end, text.Length - end);
        var rest = pending.ToString();
        if (omitBlank && !directiveOutput && rest.Trim().Length == 0) return string.Empty;
        output.Append(RenderInline(rest, ctxJson, loopVars));
        return output.ToString();
    }

    // The text of a quoted literal: without the quotes, and with a doubled quote as one
    private static string UnquoteString(string literal)
    {
        return literal.Substring(1, literal.Length - 2).Replace("\"\"", "\"");
    }

    // Split an inline-if directive into condition and branch content while preserving user spacing.
    private static void SplitInlineIfBody(string body, out string condition, out string whenTrue, out string whenFalse)
    {
        condition = string.Empty;
        whenTrue = string.Empty;
        whenFalse = string.Empty;
        if (body == null) return;

        var span = body;
        int len = span.Length;
        int i = 0;
        while (i < len && char.IsWhiteSpace(span[i])) i++;
        int start = i;
        bool inString = false; char quote = '\0';
        int parenDepth = 0;

        while (i < len)
        {
            char ch = span[i];
            if (inString)
            {
                if (ch == quote)
                {
                    if (i + 1 < len && span[i + 1] == quote)
                    {
                        i++; // skip escaped quote
                    }
                    else
                    {
                        inString = false;
                    }
                }
            }
            else
            {
                if (ch == '\'' || ch == '"')
                {
                    inString = true;
                    quote = ch;
                }
                else if (ch == '(')
                {
                    parenDepth++;
                }
                else if (ch == ')')
                {
                    if (parenDepth > 0) parenDepth--;
                }
                else if (char.IsWhiteSpace(ch) && parenDepth == 0)
                {
                    int j = i;
                    while (j < len && char.IsWhiteSpace(span[j])) j++;
                    if (j >= len) break;

                    int prev = i - 1;
                    while (prev >= start && char.IsWhiteSpace(span[prev])) prev--;
                    if (prev >= start && IsBinaryOperatorChar(span[prev]))
                    {
                        i = j;
                        continue;
                    }

                    if (StartsWithBinaryOperator(span, j) || StartsWithLogicalOperator(span, j) || EndsWithLogicalOperator(span, i))
                    {
                        i = j;
                        continue;
                    }

                    condition = span.Substring(start, i - start).Trim();
                    int contentStart = i;
                    while (contentStart < len && char.IsWhiteSpace(span[contentStart])) contentStart++;
                    var remainder = span.Substring(contentStart);
                    SplitInlineIfBranches(remainder, out whenTrue, out whenFalse);
                    // DEBUG: append hidden marker to see parsed parts in rendered output (temporary)
                    // whenTrue = whenTrue + "/*DEBUG[cond=" + condition + ";whenTrue=" + whenTrue + ";whenFalse=" + whenFalse + "]*/";
                    return;
                }
            }
            i++;
        }

        condition = span.Substring(start, i - start).Trim();
        var tail = i < len ? span.Substring(i) : string.Empty;
        SplitInlineIfBranches(tail, out whenTrue, out whenFalse);
        // DEBUG: append hidden marker to see parsed parts in rendered output (temporary)
        // whenTrue = whenTrue + "/*DEBUG[cond=" + condition + ";whenTrue=" + whenTrue + ";whenFalse=" + whenFalse + "]*/";
    }

    private static bool StartsWithBinaryOperator(string text, int index)
    {
        if (index >= text.Length) return false;
        switch (text[index])
        {
            case '=':
                // Support single '=' and '=='
                return true;
            case '!':
                return index + 1 < text.Length && text[index + 1] == '=';
            case '>':
                return true;
            case '<':
                return true;
            default:
                return false;
        }
    }

    private static bool StartsWithLogicalOperator(string text, int index)
    {
        if (index >= text.Length) return false;
        // "and" (3 chars)
        if (index + 3 <= text.Length && string.Compare(text, index, "and", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
        {
            bool beforeOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool afterOk = index + 3 >= text.Length || !char.IsLetterOrDigit(text[index + 3]);
            if (beforeOk && afterOk) return true;
        }
        // "or" (2 chars)
        if (index + 2 <= text.Length && string.Compare(text, index, "or", 0, 2, StringComparison.OrdinalIgnoreCase) == 0)
        {
            bool beforeOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool afterOk = index + 2 >= text.Length || !char.IsLetterOrDigit(text[index + 2]);
            if (beforeOk && afterOk) return true;
        }
        return false;
    }

    private static bool EndsWithLogicalOperator(string text, int index)
    {
        // index is the position of the whitespace; inspect the preceding word
        if (index <= 0 || index > text.Length) return false;
        int end = index - 1;
        // Skip any trailing whitespace before end (should not be necessary as index is whitespace position)
        while (end >= 0 && char.IsWhiteSpace(text[end])) end--;
        if (end < 0) return false;
        int start = end;
        while (start >= 0 && char.IsLetterOrDigit(text[start])) start--;
        start++;
        if (start > end) return false;
        var word = text.Substring(start, end - start + 1);
        if (string.Equals(word, "and", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(word, "or", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(word, "not", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsBinaryOperatorChar(char ch)
    {
        return ch == '=' || ch == '!' || ch == '>' || ch == '<';
    }

    private static void SplitInlineIfBranches(string remainder, out string whenTrue, out string whenFalse)
    {
        whenTrue = remainder ?? string.Empty;
        whenFalse = string.Empty;
        if (string.IsNullOrEmpty(remainder)) return;

        // markers inside a conditional token are text
        var syntax = DirectiveView(remainder);
        int depth = 0;
        int index = 0;
        while (index < remainder.Length)
        {
            int marker = syntax.IndexOf("$/", index, StringComparison.Ordinal);
            if (marker < 0) break;
            int keywordStart = marker + 2;
            while (keywordStart < remainder.Length && char.IsWhiteSpace(remainder[keywordStart])) keywordStart++;
            int keywordEnd = keywordStart;
            while (keywordEnd < remainder.Length && char.IsLetter(remainder[keywordEnd])) keywordEnd++;
            if (keywordEnd <= keywordStart)
            {
                index = keywordEnd;
                continue;
            }
            var keyword = remainder.Substring(keywordStart, keywordEnd - keywordStart).ToLowerInvariant();
            switch (keyword)
            {
                case "if":
                    depth++;
                    break;
                case "endif":
                    if (depth > 0) depth--;
                    break;
                case "else":
                    if (depth == 0)
                    {
                        whenTrue = remainder.Substring(0, marker);
                        int contentStart = keywordEnd;
                        while (contentStart < remainder.Length && char.IsWhiteSpace(remainder[contentStart])) contentStart++;
                        whenFalse = remainder.Substring(contentStart);
                        return;
                    }
                    break;
                case "elif":
                    // "A $/ elif c B $/ else C": the false branch is the inline if "$/ if c B $/ else C $/ endif"
                    if (depth == 0)
                    {
                        whenTrue = remainder.Substring(0, marker);
                        whenFalse = "$/ if" + remainder.Substring(keywordEnd) + "$/ endif";
                        return;
                    }
                    break;
            }
            index = keywordEnd;
        }
    }

    // An inline foreach, matched on the directive view of the text (ReForeachInline or ReInlineDirective: 1 = the head,
    // 2 = the variable, 3 = the path and clauses, 4 = the body): the body, taken from the text itself, for each item.
    private static string RenderInlineForeachMatch(Match match, string text, string ctxJson, Dictionary<string, string> loopVars)
    {
        var varName = match.Groups[2].Value;
        var spec = match.Groups[3].Value.Trim();
        var inlineBody = text.Substring(match.Index + match.Groups[1].Length, match.Groups[4].Length);

        string pathInline, whereInline, orderInline;
        bool orderDescInline;
        ParseForeachSpec(spec, out pathInline, out whereInline, out orderInline, out orderDescInline);

        var itemsInline = PrepareForeachItems(ctxJson, loopVars, pathInline, whereInline, orderInline, orderDescInline, varName);
        if (itemsInline.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        for (int i = 0; i < itemsInline.Count; i++)
        {
            var itemJson = itemsInline[i];
            var childVars = loopVars != null
                ? new Dictionary<string, string>(loopVars)
                : new Dictionary<string, string>();
            childVars[varName] = itemJson;
            var loopJson = string.Format("{{\"index\":{0},\"count\":{1},\"first\":{2},\"last\":{3}}}",
                i, itemsInline.Count, (i == 0 ? "true" : "false"), (i == itemsInline.Count - 1 ? "true" : "false"));
            childVars["__LOOP__" + varName] = loopJson;

            sb.Append(RenderContent(inlineBody, ctxJson, childVars, false));
        }
        return sb.ToString();
    }

    private static string RenderInline(string text, string ctxJson, Dictionary<string, string> loopVars)
    {
        // Tokens: $path.to.value$ or ${path.to.value}$, the escaping forms $'path'$ and $|path|$, and the conditional token
        // ${condition ? branch : other branch}$, where a branch is a quoted text or a path.
        // Path grammar: identifier segments separated by dots, each segment may have an optional numeric index [0]
        // Example matches: S_SCHEMA, source.qualified, source.parts[0].name, part.index()
        // Method-style () only allowed at the end (metadata); intermediate segments cannot have ()
        // One pass over all token forms: a second pass could reinterpret dollars that came from a
        // rendered value rather than from the template.
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return ReToken.Replace(text, m =>
        {
            if (m.Groups[1].Success) return SqlLiteral(ReadPath(ctxJson, loopVars, m.Groups[1].Value));
            if (m.Groups[2].Success) return SqlComment(ReadPath(ctxJson, loopVars, m.Groups[2].Value));
            if (m.Groups[3].Success) return ReadPath(ctxJson, loopVars, m.Groups[3].Value);
            var condition = m.Groups[4].Value;
            if (condition.Trim().Length == 0 || !m.Groups[5].Success)
                throw new ArgumentException("Sisula: expected conditional token ${condition ? \"text\" : \"other text\"}$, where a branch is a quoted text or a path (the else branch is optional).");
            var branch = EvalConditionInContext(condition, ctxJson, loopVars) ? m.Groups[5] : m.Groups[6];
            if (!branch.Success || branch.Length == 0) return string.Empty;
            // a literal is its text; a path renders its value as a plain token does, and the value is not read again
            return branch.Value[0] == '"' ? UnquoteString(branch.Value) : ReadPath(ctxJson, loopVars, branch.Value);
        });
    }

    // Quote a value as a SQL string literal. Doubling the single quote is not enough: a backslash
    // starts an escape sequence in some targets, a literal newline breaks the generated line, and an
    // embedded pair of dollars would close a dollar-quoted body. The escapes are \\ for a backslash,
    // '' for a quote, \n and \r for line breaks and \x24 for a dollar. A missing value is ''.
    private static string SqlLiteral(string value)
    {
        if (value == null) return "''";
        // Backslashes first, so the escapes introduced below are not escaped again.
        var s = value.Replace("\\", "\\\\");
        s = s.Replace("'", "''");
        s = s.Replace("\r", "\\r");
        s = s.Replace("\n", "\\n");
        s = s.Replace("$", "\\x24");
        return "'" + s + "'";
    }

    // Flatten a value onto one line so it cannot escape a "--" comment, and separate adjacent
    // dollars so the text cannot close a dollar-quoted body.
    private static string SqlComment(string value)
    {
        if (value == null) return string.Empty;
        var s = Regex.Replace(value, "[\\r\\n\\t]+", " ");
        return Regex.Replace(s, "\\$(?=\\$)", m => "$ ");
    }

    private static string ReadPath(string ctxJson, Dictionary<string, string> loopVars, string path)
    {
        try
        {
            var metaValue = ResolveLoopMetadataToken(loopVars, path);
            if (metaValue != null) return metaValue;

            // Determine if the path targets a loop variable first
            if (loopVars != null)
            {
                foreach (var kvp in loopVars)
                {
                    var v = kvp.Key;
                    var itemJson = kvp.Value ?? string.Empty;
                    // If this kvp is a loop metadata entry like __LOOP__<name>, expose properties as <name>.<prop>
                    if (v.StartsWith("__LOOP__", StringComparison.Ordinal))
                    {
                        var lname = v.Substring(8);
                        // Support method-style in tokens/expressions: lname.index() or lname.index
                        var p = path;
                        if (p.EndsWith("()", StringComparison.Ordinal)) p = p.Substring(0, p.Length - 2);
                        if (string.Equals(p, lname + ".index", StringComparison.Ordinal)) return JsonRead(itemJson, "$.index");
                        if (string.Equals(p, lname + ".count", StringComparison.Ordinal)) return JsonRead(itemJson, "$.count");
                        if (string.Equals(p, lname + ".first", StringComparison.Ordinal)) return JsonRead(itemJson, "$.first");
                        if (string.Equals(p, lname + ".last", StringComparison.Ordinal)) return JsonRead(itemJson, "$.last");
                        continue;
                    }
                    if (string.Equals(path, v, StringComparison.Ordinal))
                    {
                        // The entire item. An object or an array is JSON text, which reads as itself; a plain value (a
                        // string, a number, true or false) is the value itself, as OPENJSON gives it, which is not JSON
                        string whole = null;
                        try { whole = JsonRead(itemJson, "$"); }
                        catch { whole = null; }
                        return string.IsNullOrEmpty(whole) ? itemJson : whole;
                    }
                    if (path.StartsWith(v + ".", StringComparison.Ordinal))
                    {
                        var innerPath = path.Substring(v.Length + 1);
                        // strip trailing () if present (method form should map to metadata; if not, treat as normal path without ())
                        if (innerPath.EndsWith("()", StringComparison.Ordinal)) innerPath = innerPath.Substring(0, innerPath.Length - 2);
                        var inner = BuildJsonPath(innerPath);
                        return JsonRead(itemJson, inner);
                    }
                }
            }

            // Fallback to global context
            var jsonPath = BuildJsonPath(path);
            return JsonRead(ctxJson, jsonPath);
        }
        catch
        {
            return string.Empty;
        }
    }


    private static IEnumerable<string> EnumerateJsonArray(string ctxJson, string path, Dictionary<string, string> loopVars)
    {
        if (string.IsNullOrEmpty(ctxJson)) ctxJson = string.Empty;

        // Resolve against loop variable if referenced; otherwise use global context
        string baseJson = ctxJson;
        string jsonPath;
        if (loopVars != null)
        {
            foreach (var kvp in loopVars)
            {
                var v = kvp.Key;
                if (string.Equals(path, v, StringComparison.Ordinal))
                {
                    baseJson = kvp.Value ?? string.Empty;
                    jsonPath = "$";
                    goto HavePath;
                }
                if (path.StartsWith(v + ".", StringComparison.Ordinal))
                {
                    baseJson = kvp.Value ?? string.Empty;
                    jsonPath = BuildJsonPath(path.Substring(v.Length + 1));
                    goto HavePath;
                }
            }
        }
        jsonPath = path.StartsWith("$", StringComparison.Ordinal) ? path : BuildJsonPath(path);

    HavePath:
        return OpenJsonValues(baseJson, jsonPath);
    }

#if !SISULA_TEST
    // OpenJsonValues, JsonRead and ExecScalar are the only members that talk to SQL Server.
    // A test build defines SISULA_TEST and gets JsonRead and OpenJsonValues from
    // tests/SqlJsonEmulation.cs, which emulates the three JSON functions without a server.
    private static List<string> OpenJsonValues(string baseJson, string jsonPath)
    {
        var list = new List<string>();
        using (var conn = new SqlConnection("context connection=true"))
        using (var cmd = conn.CreateCommand())
        {
            conn.Open();
            // [key] is text, which sorts 0, 1, 10, 11, 2 once an array has more than ten elements, so
            // the order is the number where there is one. Property names do not cast, and keep their order.
            cmd.CommandText = "SELECT [value] FROM OPENJSON(@j, @p) ORDER BY TRY_CAST([key] AS int), [key]";
            var pj = cmd.Parameters.Add("@j", SqlDbType.NVarChar, -1); pj.Value = (object)baseJson ?? string.Empty;
            var pp = cmd.Parameters.Add("@p", SqlDbType.NVarChar, 4000); pp.Value = (object)jsonPath ?? string.Empty;
            using (var rdr = cmd.ExecuteReader())
            {
                while (rdr.Read())
                {
                    // OPENJSON returns NVARCHAR(MAX) for value in default schema
                    list.Add(rdr.IsDBNull(0) ? string.Empty : rdr.GetString(0));
                }
            }
        }
        return list;
    }

    private static string JsonRead(string json, string jsonPath)
    {
        if (string.IsNullOrEmpty(json)) return string.Empty;
        // Prefer scalar via JSON_VALUE (NVARCHAR(4000)); otherwise fall back to JSON_QUERY (NVARCHAR(MAX))
        var scalar = ExecScalar("SELECT JSON_VALUE(@j, @p)", json, jsonPath);
        if (!string.IsNullOrEmpty(scalar)) return scalar;
        var complex = ExecScalar("SELECT JSON_QUERY(@j, @p)", json, jsonPath);
        return complex ?? string.Empty;
    }

    private static string ExecScalar(string sql, string json, string path)
    {
        using (var conn = new SqlConnection("context connection=true"))
        using (var cmd = conn.CreateCommand())
        {
            conn.Open();
            cmd.CommandText = sql;
            var pj = cmd.Parameters.Add("@j", SqlDbType.NVarChar, -1); pj.Value = (object)json ?? string.Empty;
            var pp = cmd.Parameters.Add("@p", SqlDbType.NVarChar, 4000); pp.Value = (object)path ?? string.Empty;
            var result = cmd.ExecuteScalar();
            return result == null || result is DBNull ? null : (string)result;
        }
    }
#endif


    private static string BuildJsonPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "$";
        if (path.StartsWith("$", StringComparison.Ordinal)) return path;
        var sb = new StringBuilder("$");
        var segments = path.Split('.');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment)) continue;
            int bracketIndex = segment.IndexOf('[');
            var prop = bracketIndex >= 0 ? segment.Substring(0, bracketIndex) : segment;
            var suffix = bracketIndex >= 0 ? segment.Substring(bracketIndex) : string.Empty;
            if (!string.IsNullOrEmpty(prop))
            {
                sb.Append('.').Append('"').Append(prop.Replace("\"", "\"\"")).Append('"');
            }
            if (!string.IsNullOrEmpty(suffix))
            {
                sb.Append(suffix);
            }
        }
        return sb.ToString();
    }

    private static string TryResolveLoopMetadata(Dictionary<string, string> loopVars, string token, string currentVar)
    {
        if (loopVars == null || string.IsNullOrEmpty(token)) return null;
        // Attempt exact match first (token already includes variable name)
        var meta = ResolveLoopMetadataToken(loopVars, token);
        if (meta != null) return meta;
        if (!string.IsNullOrEmpty(currentVar) && !token.StartsWith(currentVar + ".", StringComparison.Ordinal))
        {
            meta = ResolveLoopMetadataToken(loopVars, currentVar + "." + token);
            if (meta != null) return meta;
        }
        return null;
    }

    private static object ConvertLoopMetadataValue(string raw)
    {
        if (raw == null) return null;
        double d;
        if (TryParseDoubleInvariant(raw, out d)) return d;
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase)) return null;
        return raw;
    }

    private static string ResolveLoopMetadataToken(Dictionary<string, string> loopVars, string path)
    {
        if (loopVars == null || string.IsNullOrEmpty(path)) return null;
        int dot = path.IndexOf('.');
        if (dot <= 0) return null;
        var varName = path.Substring(0, dot);
        var remainder = path.Substring(dot + 1);
        if (string.IsNullOrEmpty(remainder)) return null;
        if (remainder.EndsWith("()", StringComparison.Ordinal)) remainder = remainder.Substring(0, remainder.Length - 2);
        if (!IsLoopMetadataProperty(remainder)) return null;
        string metaJson;
        if (!loopVars.TryGetValue("__LOOP__" + varName, out metaJson)) return null;
        return JsonRead(metaJson, "$." + remainder);
    }

    private static bool IsLoopMetadataProperty(string name)
    {
        return string.Equals(name, "index", StringComparison.Ordinal)
            || string.Equals(name, "count", StringComparison.Ordinal)
            || string.Equals(name, "first", StringComparison.Ordinal)
            || string.Equals(name, "last", StringComparison.Ordinal);
    }
}
