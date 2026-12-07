{{- define "kobra.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "kobra.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{- define "kobra.selectorLabels" -}}
app.kubernetes.io/name: {{ include "kobra.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "kobra.labels" -}}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{ include "kobra.selectorLabels" . }}
app.kubernetes.io/version: {{ .Values.image.tag | default .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{- define "kobra.claimName" -}}
{{- .Values.persistence.existingClaim | default (include "kobra.fullname" .) }}
{{- end }}

{{- define "kobra.slicerName" -}}
{{- printf "%s-slicer" (include "kobra.fullname" . | trunc 56 | trimSuffix "-") -}}
{{- end -}}

{{- define "kobra.slicerSelector" -}}
app.kubernetes.io/name: {{ include "kobra.slicerName" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/component: slicer
{{- end -}}

{{- define "kobra.slicerContainer" -}}
- name: slicer
  image: "{{ .Values.slicer.image.repository }}:{{ .Values.slicer.image.tag | default .Chart.AppVersion }}"
  imagePullPolicy: {{ .Values.slicer.image.pullPolicy }}
  securityContext:
    allowPrivilegeEscalation: false
    readOnlyRootFilesystem: true
    runAsNonRoot: true
    runAsUser: 1654
    runAsGroup: 1654
    capabilities:
      drop: [ALL]
  ports:
    - name: slicer-http
      containerPort: 8080
  env:
    {{- if eq .Values.slicer.mode "sidecar" }}
    # Shares the Pod network with the monitor: listen on localhost only.
    - name: SLICER_BIND
      value: "127.0.0.1"
    {{- end }}
    - name: SLICER_TOKEN
      valueFrom:
        secretKeyRef:
          name: {{ include "kobra.slicerTokenSecret" . }}
          key: token
    - name: SLICER_MAX_TRIANGLES
      value: {{ .Values.slicer.maxTriangles | int64 | quote }}
    - name: SLICER_MAX_SLICE_TIME
      value: {{ .Values.slicer.maxSliceTime | int64 | quote }}
  # exec rather than httpGet: in sidecar mode the slicer listens on 127.0.0.1 only.
  livenessProbe:
    exec: { command: [python3, -c, "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8080/healthz', timeout=5)"] }
    initialDelaySeconds: 10
    periodSeconds: 30
    timeoutSeconds: 10
  readinessProbe:
    exec: { command: [python3, -c, "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8080/healthz', timeout=5)"] }
    periodSeconds: 10
    timeoutSeconds: 10
  resources:
    {{- toYaml .Values.slicer.resources | nindent 4 }}
  volumeMounts:
    - name: slicer-tmp
      mountPath: /tmp
{{- end -}}

{{/* Secret with the token the monitor sends to the slicer (#55). */}}
{{- define "kobra.slicerTokenSecret" -}}
{{- .Values.slicer.existingTokenSecret | default (printf "%s-token" (include "kobra.slicerName" .)) -}}
{{- end }}
