// 3D view of a print's layers (#78): WebGL lines, no library. Drag to rotate, pinch or scroll to
// zoom, double-click to reset. The layer viewer in slice-preview.js feeds it the layers to show.
window.modelView = (() => {
  const VERTEX = `
    attribute vec3 position;
    uniform mat4 matrix;
    uniform float minZ, maxZ, currentZ, fixedShade;
    varying float shade;
    void main() {
      gl_Position = matrix * vec4(position, 1.0);
      float height = (position.z - minZ) / max(maxZ - minZ, 0.001);
      shade = fixedShade > 0.0 ? fixedShade : abs(position.z - currentZ) < 0.001 ? 1.2 : 0.35 + 0.55 * height;
    }`;
  const FRAGMENT = `
    precision mediump float;
    uniform vec3 colour;
    varying float shade;
    void main() { gl_FragColor = vec4(min(colour * shade, vec3(1.0)), 1.0); }`;

  // Column-major 4x4 matrices, as WebGL expects them.
  const multiply = (a, b) => {
    const out = new Float32Array(16);
    for (let column = 0; column < 4; column++)
      for (let row = 0; row < 4; row++) {
        let sum = 0;
        for (let k = 0; k < 4; k++) sum += a[k * 4 + row] * b[column * 4 + k];
        out[column * 4 + row] = sum;
      }
    return out;
  };
  const translate = (x, y, z) => new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, z, 1]);
  const rotateX = angle => { const c = Math.cos(angle), s = Math.sin(angle); return new Float32Array([1, 0, 0, 0, 0, c, s, 0, 0, -s, c, 0, 0, 0, 0, 1]); };
  const rotateZ = angle => { const c = Math.cos(angle), s = Math.sin(angle); return new Float32Array([c, s, 0, 0, -s, c, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]); };
  const perspective = (fieldOfView, aspect, near, far) => {
    const f = 1 / Math.tan(fieldOfView / 2);
    return new Float32Array([f / aspect, 0, 0, 0, 0, f, 0, 0, 0, 0, (far + near) / (near - far), -1, 0, 0, 2 * far * near / (near - far), 0]);
  };

  const hexToRgb = hex => {
    const value = parseInt((hex || '#5b9bff').slice(1, 7), 16);
    return [((value >> 16) & 255) / 255, ((value >> 8) & 255) / 255, (value & 255) / 255];
  };

  function create(canvas, onChange) {
    const gl = canvas.getContext('webgl', { antialias: true, alpha: true });
    if (!gl) return null;
    const shader = (type, source) => {
      const result = gl.createShader(type);
      gl.shaderSource(result, source);
      gl.compileShader(result);
      if (!gl.getShaderParameter(result, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(result));
      return result;
    };
    const program = gl.createProgram();
    gl.attachShader(program, shader(gl.VERTEX_SHADER, VERTEX));
    gl.attachShader(program, shader(gl.FRAGMENT_SHADER, FRAGMENT));
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) return null;
    const uniform = name => gl.getUniformLocation(program, name);
    const position = gl.getAttribLocation(program, 'position');
    const model = gl.createBuffer();
    const plate = gl.createBuffer();
    let modelVertices = 0, plateVertices = 0, outlineVertices = 0;

    // Camera: orbit around the middle of the bed, and zooming in moves to the print. Yaw 45° and 30° up looks from the front left,
    // like the thumbnail.
    const DEFAULT = { yaw: Math.PI / 4, elevation: Math.PI / 6, zoom: 1 };
    let camera = { ...DEFAULT };
    let bounds = null;
    let bed = null;

    function setModel(vertices, box, plateBox) {
      bounds = box;
      bed = plateBox || null;
      gl.bindBuffer(gl.ARRAY_BUFFER, model);
      gl.bufferData(gl.ARRAY_BUFFER, vertices, gl.STATIC_DRAW);
      modelVertices = vertices.length / 3;
      // The printer's bed with a line every 50 mm. G-code that doesn't say how big that is gets a box around the print.
      const margin = Math.max(box.maxX - box.minX, box.maxY - box.minY) * 0.05;
      const [x0, x1, y0, y1] = bed ? [bed.minX, bed.maxX, bed.minY, bed.maxY]
        : [box.minX - margin, box.maxX + margin, box.minY - margin, box.maxY + margin];
      const z = bed ? 0 : box.minZ;
      const lines = [x0, y0, z, x1, y0, z, x1, y0, z, x1, y1, z, x1, y1, z, x0, y1, z, x0, y1, z, x0, y0, z];
      outlineVertices = lines.length / 3;
      if (bed) {
        for (let x = x0 + 50; x < x1 - 1; x += 50) lines.push(x, y0, z, x, y1, z);
        for (let y = y0 + 50; y < y1 - 1; y += 50) lines.push(x0, y, z, x1, y, z);
      }
      const outline = new Float32Array(lines);
      gl.bindBuffer(gl.ARRAY_BUFFER, plate);
      gl.bufferData(gl.ARRAY_BUFFER, outline, gl.STATIC_DRAW);
      plateVertices = outline.length / 3;
    }

    function draw(size, ratio, colour, currentZ) {
      canvas.width = canvas.height = Math.round(size * ratio);
      canvas.style.width = canvas.style.height = `${size}px`;
      gl.viewport(0, 0, canvas.width, canvas.height);
      gl.clearColor(0, 0, 0, 0);
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
      if (!bounds) return;
      gl.enable(gl.DEPTH_TEST);
      gl.useProgram(program);
      const centre = [(bounds.minX + bounds.maxX) / 2, (bounds.minY + bounds.maxY) / 2, (bounds.minZ + bounds.maxZ) / 2];
      let radius = Math.max(1, Math.hypot(bounds.maxX - bounds.minX, bounds.maxY - bounds.minY, bounds.maxZ - bounds.minZ) / 2);
      if (bed) {
        // Unzoomed the whole bed is in view, so you see where the print lies on it.
        const whole = Math.min(1, Math.max(0, (camera.zoom - 0.4) / 0.6));
        centre[0] += ((bed.minX + bed.maxX) / 2 - centre[0]) * whole;
        centre[1] += ((bed.minY + bed.maxY) / 2 - centre[1]) * whole;
        radius = Math.max(radius, Math.hypot(bed.maxX - bed.minX, bed.maxY - bed.minY) / 2);
      }
      const fieldOfView = Math.PI / 5;
      const distance = radius / Math.sin(fieldOfView / 2) * camera.zoom;
      let matrix = perspective(fieldOfView, 1, distance / 100, distance + radius * 4);
      matrix = multiply(matrix, translate(0, 0, -distance));
      matrix = multiply(matrix, rotateX(camera.elevation - Math.PI / 2));
      matrix = multiply(matrix, rotateZ(camera.yaw));
      matrix = multiply(matrix, translate(-centre[0], -centre[1], -centre[2]));
      gl.uniformMatrix4fv(uniform('matrix'), false, matrix);
      gl.uniform1f(uniform('minZ'), bounds.minZ);
      gl.uniform1f(uniform('maxZ'), bounds.maxZ);
      gl.uniform1f(uniform('currentZ'), currentZ);
      gl.enableVertexAttribArray(position);

      gl.uniform3fv(uniform('colour'), [0.55, 0.55, 0.55]);
      gl.uniform1f(uniform('fixedShade'), 1);
      gl.bindBuffer(gl.ARRAY_BUFFER, plate);
      gl.vertexAttribPointer(position, 3, gl.FLOAT, false, 0, 0);
      gl.drawArrays(gl.LINES, 0, outlineVertices);
      gl.uniform1f(uniform('fixedShade'), 0.45);
      gl.drawArrays(gl.LINES, outlineVertices, plateVertices - outlineVertices);

      gl.uniform3fv(uniform('colour'), hexToRgb(colour));
      gl.uniform1f(uniform('fixedShade'), 0);
      gl.bindBuffer(gl.ARRAY_BUFFER, model);
      gl.vertexAttribPointer(position, 3, gl.FLOAT, false, 0, 0);
      gl.drawArrays(gl.LINES, 0, modelVertices);
    }

    // Drag to rotate, two fingers to zoom, wheel to zoom, double-click to reset.
    const pointers = new Map();
    let pinch = null;
    canvas.addEventListener('pointerdown', event => {
      canvas.setPointerCapture(event.pointerId);
      pointers.set(event.pointerId, { x: event.clientX, y: event.clientY });
      pinch = null;
    });
    canvas.addEventListener('pointermove', event => {
      const previous = pointers.get(event.pointerId);
      if (!previous) return;
      const point = { x: event.clientX, y: event.clientY };
      pointers.set(event.pointerId, point);
      if (pointers.size === 1) {
        camera.yaw += (point.x - previous.x) * 0.01;
        camera.elevation = Math.min(Math.PI / 2 - 0.01, Math.max(-Math.PI / 2 + 0.01, camera.elevation + (point.y - previous.y) * 0.01));
      } else if (pointers.size === 2) {
        const [a, b] = [...pointers.values()];
        const spread = Math.hypot(a.x - b.x, a.y - b.y);
        if (pinch) camera.zoom = Math.min(5, Math.max(0.05, camera.zoom * pinch / Math.max(spread, 1)));
        pinch = spread;
      }
      onChange();
    });
    const release = event => { pointers.delete(event.pointerId); pinch = null; };
    canvas.addEventListener('pointerup', release);
    canvas.addEventListener('pointercancel', release);
    canvas.addEventListener('wheel', event => {
      event.preventDefault();
      camera.zoom = Math.min(5, Math.max(0.05, camera.zoom * Math.exp(event.deltaY * 0.001)));
      onChange();
    }, { passive: false });
    canvas.addEventListener('dblclick', () => { camera = { ...DEFAULT }; onChange(); });

    return { setModel, draw, reset() { camera = { ...DEFAULT }; } };
  }

  return { create };
})();
