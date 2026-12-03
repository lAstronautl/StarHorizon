package horizon.bridge;

import java.util.List;
import java.util.Map;

/** Writes the flat JSON objects of the bridge protocol (strings, numbers, one nested object of numbers). */
final class Json{
    private Json(){
    }

    static String object(Object... keyValues){
        StringBuilder out = new StringBuilder("{");
        for(int i = 0; i < keyValues.length; i += 2){
            if(i > 0) out.append(',');
            string(out, (String)keyValues[i]);
            out.append(':');
            value(out, keyValues[i + 1]);
        }
        return out.append('}').toString();
    }

    /** A whole object from a map, its values written as {@link #object} writes them. */
    static String write(Map<String, Object> fields){
        StringBuilder out = new StringBuilder();
        value(out, fields);
        return out.toString();
    }

    @SuppressWarnings("unchecked")
    private static void value(StringBuilder out, Object value){
        if(value == null){
            out.append("null");
        }else if(value instanceof Number || value instanceof Boolean){
            out.append(value);
        }else if(value instanceof List){
            out.append('[');
            boolean first = true;
            for(Object item : (List<?>)value){
                if(!first) out.append(',');
                first = false;
                value(out, item);
            }
            out.append(']');
        }else if(value instanceof Map){
            out.append('{');
            boolean first = true;
            for(Map.Entry<String, Object> e : ((Map<String, Object>)value).entrySet()){
                if(!first) out.append(',');
                first = false;
                string(out, e.getKey());
                out.append(':');
                value(out, e.getValue());
            }
            out.append('}');
        }else{
            string(out, value.toString());
        }
    }

    private static void string(StringBuilder out, String s){
        out.append('"');
        for(int i = 0; i < s.length(); i++){
            char c = s.charAt(i);
            switch(c){
                case '"': out.append("\\\""); break;
                case '\\': out.append("\\\\"); break;
                case '\n': out.append("\\n"); break;
                case '\r': out.append("\\r"); break;
                case '\t': out.append("\\t"); break;
                default:
                    if(c < 0x20){
                        out.append(String.format("\\u%04x", (int)c));
                    }else{
                        out.append(c);
                    }
            }
        }
        out.append('"');
    }
}
