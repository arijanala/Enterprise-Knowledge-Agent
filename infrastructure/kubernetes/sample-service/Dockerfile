FROM python:3.12-alpine

RUN addgroup -S app && adduser -S -G app app
WORKDIR /app
COPY app.py .

USER app
ENV PORT=8080 \
    APP_VERSION=1.0.0 \
    SERVICE_NAME=payments-api \
    SIMULATED_STATE=healthy \
    SIMULATED_DEGRADATION="elevated request latency during a simulated traffic burst (demo only)"
EXPOSE 8080
CMD ["python", "/app/app.py"]
