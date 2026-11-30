FROM debian:trixie-slim
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        ca-certificates calibre fonts-dejavu-core gunicorn poppler-utils python3-flask python3-pil \
        tesseract-ocr tesseract-ocr-eng zbar-tools \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY app.py config.py importer.py indexing.py indexing_queue.py jellyfin.py \
     library_operations.py library_writer.py management.py staged_uploads.py uploads.py wsgi.py ./
COPY identification/ ./identification/
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 HOME=/tmp
USER 10001:10001
EXPOSE 8080
CMD ["gunicorn", "--bind=0.0.0.0:8080", "--workers=1", "--threads=4", "--timeout=360", "--worker-tmp-dir=/tmp", "wsgi:app"]
