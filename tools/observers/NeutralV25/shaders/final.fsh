#version 120

uniform sampler2D colortex0;
varying vec2 screenUv;

void main() {
    gl_FragColor = texture2D(colortex0, screenUv);
}
